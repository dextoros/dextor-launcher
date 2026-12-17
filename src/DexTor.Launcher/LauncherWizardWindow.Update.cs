using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using DexTor.Contracts;

using static DexTor.Launcher.WizardDesign;

namespace DexTor.Launcher;

/// <summary>
/// The wizard's pages for updating DexTor OS on an existing stick, and for a Secure Storage that
/// an interrupted update left saved on this PC.
/// </summary>
/// <remarks>
/// <para>
/// An update is offered once, after the stick was verified at start: "Update" goes through the
/// usual image step and then to a progress page with four stages - saving Secure Storage,
/// writing the USB drive, restoring Secure Storage, done; "Start current version" starts what is
/// on the stick. A check that gives no answer offers nothing: the page shown is the one a
/// launcher without this feature shows.
/// </para>
/// <para>
/// A saved storage is announced before anything else is offered. Restoring it goes through the
/// usual image and drive steps, erase confirmation included; creating a drive without it needs
/// its own explicit answer. Nothing here deletes a saved storage.
/// </para>
/// </remarks>
internal sealed partial class LauncherWizardWindow
{
    private enum UpdateMode
    {
        None,

        /// <summary>The stick that is plugged in is being updated; the image step leads to the update, not to the drive list.</summary>
        Update,

        /// <summary>A saved storage is being put on a drive the operator picks.</summary>
        Recover
    }

    private static readonly string[] UpdateStageKeys =
    [
        "launcher.update.progress.stage_save",
        "launcher.update.progress.stage_write",
        "launcher.update.progress.stage_restore",
        "launcher.update.progress.stage_done"
    ];

    private UpdateMode _updateMode;
    private PendingStorageBackup? _recoverBackup;
    private bool _pendingBackupDismissed;
    private bool _updateDeclined;
    private bool _updateRunning;
    private bool _updateWriting;
    private StageChecklist? _updateStages;

    /// <summary>Shows the current update page again, for a language change; null on every other page.</summary>
    private Action? _updateView;

    /// <summary>What the primary button does on an update page; null on every other page.</summary>
    private Func<Task>? _updatePrimary;

    /// <summary>The secondary button's action of the current page, for tests.</summary>
    internal Task SecondaryAsync() => _secondaryAction is { } action ? action() : Task.CompletedTask;

    private void ResetUpdateState()
    {
        _updateMode = UpdateMode.None;
        _recoverBackup = null;
    }

    /// <summary>Which of several saved copies the page shows.</summary>
    private int _pendingIndex;

    /// <summary>Every saved copy that is not known to be back on a stick, oldest first.</summary>
    private IReadOnlyList<PendingStorageBackup> FindPendingStorageBackups()
    {
        try
        {
            return _dependencies.FindPendingStorageBackups?.Invoke() ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// A verified, ready stick is asked first: a saved copy it proves redundant - it names the
    /// copy, or it was never erased since the copy was made - is removed without a question.
    /// </summary>
    private void ReconcileSavedStorage(string? usbRoot)
    {
        if (string.IsNullOrWhiteSpace(usbRoot)) return;
        try
        {
            _dependencies.ReconcileStorageBackups?.Invoke(usbRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // No evidence could be read: every copy stays.
        }
    }

    private static string SavedOn(PendingStorageBackup backup) =>
        backup.Manifest.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    /// <summary>Shows the next of several saved copies, for the person to choose between them.</summary>
    internal void ShowNextSavedStorage()
    {
        var pending = FindPendingStorageBackups();
        if (pending.Count == 0) return;
        _pendingIndex = (_pendingIndex + 1) % pending.Count;
        ShowPendingStorageBackup(pending, _pendingIndex);
    }

    /// <summary>
    /// "Delete the saved copy": permanent, so it is asked with an acknowledgement, and only the
    /// copy that is on the page goes.
    /// </summary>
    internal async Task DeleteSavedStorageAsync()
    {
        var pending = FindPendingStorageBackups();
        if (pending.Count == 0 || _dependencies.DeleteStorageBackup is not { } delete) return;
        var backup = pending[Math.Clamp(_pendingIndex, 0, pending.Count - 1)];
        var confirmed = _dependencies.ConfirmDeleteStorageBackup is { } confirm
            ? confirm(backup)
            : AskConfirmation(this, _localizer,
                _localizer.T("launcher.update.pending.delete_confirm", Args(("date", SavedOn(backup)))),
                _localizer.T("launcher.update.pending.delete_yes"),
                _localizer.T("launcher.update.pending.create_without_restore_no"),
                destructive: true,
                acknowledgement: _localizer.T("launcher.wizard.usb.acknowledge"));
        if (!confirmed) return;
        delete(backup);
        _pendingIndex = 0;
        ResetUpdateState();
        await ShowHostCheckAsync();
    }

    // ------------------------------------------------------------------ a storage saved on this PC

    /// <summary>
    /// Shows the page for a storage an interrupted update left on this PC; false when there is
    /// none, or the operator already answered "not now" in this run.
    /// </summary>
    private bool TryShowPendingStorageBackup()
    {
        if (_pendingBackupDismissed || FindPendingStorageBackups() is not { Count: > 0 } all)
        {
            return false;
        }

        _pendingIndex = Math.Clamp(_pendingIndex, 0, all.Count - 1);
        ShowPendingStorageBackup(all, _pendingIndex);
        return true;
    }

    private void ShowPendingStorageBackup(IReadOnlyList<PendingStorageBackup> all, int index)
    {
        var pending = all[index];
        SetStep(LauncherWizardStep.HostCheck);
        var page = CreatePage(
            _localizer.T("launcher.update.pending.title"),
            _localizer.T("launcher.update.pending.description"));
        var card = CreateInfoPanel();
        card.Name = "WizardStatusCard";
        card.Controls.Add(CreateCaption(_localizer.T("launcher.update.pending.caption")));
        var saved = CreateRow("WizardPendingStorage", WizardIcon.ShieldCheck,
            _localizer.T("launcher.update.pending.saved", Args(
                ("date", SavedOn(pending)),
                ("size", FormatSize(pending.Manifest.StoredBytes, _localizer)))),
            _localizer.T("launcher.update.pending.saved_detail"));
        card.Controls.Add(saved);
        if (_existingUsbVerified)
        {
            // The stick that is plugged in is a working one and proved neither that it has
            // this storage nor that it was never erased: restoring would replace what it holds.
            card.Controls.Add(CreateNotice("WizardPendingReplaceNotice", Tone.Warning, WizardIcon.Info,
                _localizer.T("launcher.update.pending.replace_notice", Args(("date", SavedOn(pending))))));
        }

        card.Controls.Add(CreateNotice("WizardPendingNotice", Tone.Warning, WizardIcon.Info, _localizer.T("launcher.update.pending.kept_notice")));
        if (all.Count > 1)
        {
            // Never picked silently: each saved copy is shown with its date and size.
            card.Controls.Add(CreateLink("WizardPendingNext",
                _localizer.T("launcher.update.pending.next", Args(
                    ("index", (index + 1).ToString(CultureInfo.InvariantCulture)),
                    ("count", all.Count.ToString(CultureInfo.InvariantCulture)))),
                () =>
                {
                    ShowNextSavedStorage();
                    return Task.CompletedTask;
                }));
        }

        if (_dependencies.DeleteStorageBackup is not null)
        {
            card.Controls.Add(CreateLink("WizardPendingDelete", _localizer.T("launcher.update.pending.delete"), DeleteSavedStorageAsync));
        }

        AddToPage(page, card);
        _pageStatus = saved.TitleText;
        _pageDetail = saved.DetailText;
        ConfigureActions(false, _localizer.T("launcher.update.pending.restore"), true, PrimaryMark.Arrow,
            secondaryText: _localizer.T("launcher.update.pending.skip"),
            secondaryAction: () =>
            {
                // Not restored and not deleted: it is announced again at the next start.
                _pendingBackupDismissed = true;
                ResetUpdateState();
                return ShowHostCheckAsync();
            });
        _updatePrimary = () => BeginRecoveryAsync(pending);
        _updateView = () =>
        {
            var current = FindPendingStorageBackups();
            if (current.Count > 0) ShowPendingStorageBackup(current, Math.Clamp(_pendingIndex, 0, current.Count - 1));
        };
    }

    /// <summary>A line of text that is an action, like the site link in the footer.</summary>
    private WizardText CreateLink(string name, string text, Func<Task> action)
    {
        var link = new WizardText(14, 600, 20, WizardDesign.Link)
        {
            Name = name, Text = text, Cursor = System.Windows.Forms.Cursors.Hand, Margin = S(0, 10, 0, 0)
        };
        link.Click += async (_, _) => await RunGuardedAsync(action);
        link.MouseEnter += (_, _) => link.ForeColor = WizardDesign.Text;
        link.MouseLeave += (_, _) => link.ForeColor = WizardDesign.Link;
        return link;
    }

    /// <summary>Restoring one particular saved copy - always a named one, never "whichever is there".</summary>
    private async Task BeginRecoveryAsync(PendingStorageBackup pending)
    {
        _updateMode = UpdateMode.Recover;
        _recoverBackup = pending;
        _pendingBackupDismissed = true;
        _lastCreateResult = null;
        _selectedUsb = null;
        if (_preparedImage?.Success == true)
        {
            await ShowUsbAsync();
        }
        else
        {
            await ShowImageAsync();
        }
    }

    /// <summary>
    /// Before a drive is erased: a storage being restored must fit on it, and creating a drive
    /// while a saved storage waits on this PC needs an explicit answer. With neither, nothing is asked.
    /// </summary>
    private bool ConfirmStorageChoice(UsbDriveSnapshot selected, PendingStorageBackup? recovering)
    {
        if (recovering is not null)
        {
            if (selected.TotalSizeBytes is { } capacity
                && _preparedImage is { SourceSizeBytes: > 0 } image
                && !UsbProvisioningCapacity.FitsDataImageSize(capacity, image.SourceSizeBytes, recovering.Manifest.LogicalSizeBytes))
            {
                if (_usbStatus is not null && _usbStatusMark is not null && _usbDetails is not null)
                {
                    _usbStatus.Text = _localizer.T("launcher.wizard.usb.status_read_only_space");
                    _usbStatusMark.Kind = RowStatus.Kind.Error;
                    _usbDetails.Text = _localizer.T(UsbProvisionerClient.StorageDoesNotFitKey);
                }

                return false;
            }

            // A working DexTor stick has a storage of its own, the same age as the copy or
            // newer. Putting the copy over it is said in so many words and acknowledged.
            if (_dependencies.StickHoldsStorage?.Invoke(selected.RootPath) == true)
            {
                return _dependencies.ConfirmReplaceStorage is { } confirmReplace
                    ? confirmReplace(recovering)
                    : AskConfirmation(this, _localizer,
                        _localizer.T("launcher.update.pending.replace_confirm", Args(("date", SavedOn(recovering)))),
                        _localizer.T("launcher.update.pending.replace_yes"),
                        _localizer.T("launcher.update.pending.create_without_restore_no"),
                        destructive: true,
                        acknowledgement: _localizer.T("launcher.wizard.usb.acknowledge"));
            }

            return true;
        }

        if (FindPendingStorageBackups() is not { Count: > 0 } saved)
        {
            return true;
        }

        var pending = saved[0];
        return _dependencies.ConfirmCreateWithoutRestore is { } confirm
            ? confirm(pending)
            : AskConfirmation(this, _localizer,
                _localizer.T("launcher.update.pending.create_without_restore"),
                _localizer.T("launcher.update.pending.create_without_restore_yes"),
                _localizer.T("launcher.update.pending.create_without_restore_no"),
                destructive: true);
    }

    // ------------------------------------------------------------------ the offer

    /// <summary>
    /// After the stick was verified: asks whether the server has a newer DexTor OS and shows the
    /// offer if it has. True when a page was shown (or the check was walked away from); false
    /// when the caller goes on to the ready page as it always did.
    /// </summary>
    private async Task<bool> TryOfferOsUpdateAsync(Func<bool> stillCurrent)
    {
        if (_dependencies.CheckOsUpdate is not { } check || _dependencies.UpdateUsb is null || _updateDeclined
            || _environment?.Context.DextorRootPath is not { Length: > 0 } usbRoot)
        {
            return false;
        }

        if (_pageDetail is not null) _pageDetail.Text = _localizer.T("launcher.update.checking");
        OsUpdateDecision decision;
        try
        {
            decision = await check(usbRoot, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // No network, a server error: never an error for the person - they start what they have.
            return false;
        }

        if (!stillCurrent()) return true;
        if (!decision.IsAvailable) return false;
        ShowOsUpdateOffer(decision);
        return true;
    }

    private void ShowOsUpdateOffer(OsUpdateDecision decision)
    {
        SetStep(LauncherWizardStep.Complete);
        // Without a version on the stick nothing says the server's image is newer - only that
        // it is another one. The page then says exactly that.
        var versionKnown = decision.Installed is not null;
        var available = decision.Available?.ToString() ?? _localizer.T("launcher.update.offer.version_new");
        var page = CreatePage(
            _localizer.T(versionKnown ? "launcher.update.offer.title" : "launcher.update.offer.title_different"),
            _localizer.T(versionKnown ? "launcher.update.offer.description" : "launcher.update.offer.description_different"));
        var card = CreateInfoPanel();
        card.Name = "WizardStatusCard";
        card.Controls.Add(CreateCaption(_localizer.T("launcher.update.caption")));
        var versions = CreateRow("WizardUpdateVersions", WizardIcon.Download,
            versionKnown
                ? _localizer.T("launcher.update.offer.versions", Args(("installed", decision.Installed!.ToString()), ("available", available)))
                : _localizer.T("launcher.update.offer.versions_unknown", Args(("available", available))),
            _localizer.T("launcher.update.offer.versions_detail"));
        card.Controls.Add(versions);
        card.Controls.Add(CreateRow("WizardUpdateStorage", WizardIcon.ShieldCheck,
            _localizer.T("launcher.update.offer.storage_kept"),
            _localizer.T("launcher.update.offer.storage_kept_detail")));
        card.Controls.Add(CreateNotice("WizardUpdateFilesNotice", Tone.Warning, WizardIcon.Info, _localizer.T("launcher.update.offer.other_files")));
        AddToPage(page, card);
        _pageStatus = versions.TitleText;
        _pageDetail = versions.DetailText;
        ConfigureActions(false, _localizer.T("launcher.update.offer.update"), true, PrimaryMark.Arrow,
            secondaryText: _localizer.T("launcher.update.offer.start_current"),
            secondaryAction: StartCurrentVersionAsync);
        _updatePrimary = () =>
        {
            _updateMode = UpdateMode.Update;
            _recoverBackup = null;
            return ShowImageAsync();
        };
        _updateView = () => ShowOsUpdateOffer(decision);
    }

    private async Task StartCurrentVersionAsync()
    {
        // Declined for this run: going back through the PC check does not ask again.
        _updateDeclined = true;
        ResetUpdateState();
        await ShowExistingUsbReadyAsync();
        if (_environment?.Context.DextorRootPath is { Length: > 0 } usbRoot)
        {
            await StartVmCheckedAsync(usbRoot);
        }
    }

    // ------------------------------------------------------------------ the update

    private void BuildUpdatePage(bool failed)
    {
        SetStep(LauncherWizardStep.Create, failed);
        var page = CreatePage(
            _localizer.T("launcher.update.progress.title"),
            _localizer.T(failed ? "launcher.update.failed.title" : "launcher.update.progress.description"));
        _activatedBeforeDriveLetter = false;
        _transferStage = null;
        _transferSamples.Clear();
        _smoothedSpeed = null;
        var card = CreateInfoPanel();
        card.Name = "WizardStatusCard";
        card.Controls.Add(CreateCaption(_localizer.T("launcher.update.caption")));
        // The creation page's own checklist stays out of it: this page has its four stages.
        _createStages = null;
        _updateStages = new StageChecklist { Name = "WizardUpdateStages", Width = S(RowWidth), Margin = S(0, 0, 0, 0) };
        _updateStages.SetStages(UpdateStageKeys.Select(key => _localizer.T(key)).ToArray());
        _updateStages.Advance(0);
        card.Controls.Add(_updateStages);
        _pageStatus = new WizardText(14, 600, 20, WizardDesign.Text) { Name = "WizardStatusTitle", Visible = false };
        _pageDetail = new WizardText(14, 400, 20, WizardDesign.TextSecondary) { Name = "WizardStatusDetail", Visible = !failed, WrapWidth = S(RowWidth) };
        card.Controls.Add(_pageStatus);
        card.Controls.Add(_pageDetail);
        _transferStats = new TransferStatsView(56) { Name = "WizardTransferStats", Width = S(RowWidth), Visible = false, Margin = S(0, 4, 0, 0) };
        card.Controls.Add(_transferStats);
        _pageProgress = new WizardProgressBar { Name = "WizardProgressBar", Width = S(RowWidth), Margin = S(0, 12, 0, 0), Maximum = 1000 };
        card.Controls.Add(_pageProgress);
        _statusCard = card;
        AddToPage(page, card);
    }

    /// <summary>The image is ready: saves Secure Storage, rewrites the stick and puts the storage back.</summary>
    private async Task RunOsUpdateAsync()
    {
        if (_dependencies.UpdateUsb is not { } updateUsb
            || _preparedImage is not { Success: true } image
            || _environment?.Context.DextorRootPath is not { Length: > 0 } usbRoot)
        {
            ResetUpdateState();
            await ShowUsbAsync();
            return;
        }

        _lastCreateImage = image.LocalImagePath;
        _lastCreateResult = null;
        BuildUpdatePage(failed: false);
        _pageDetail!.Text = _localizer.T("launcher.update.progress.checking");
        _pageProgress!.IsIndeterminate = true;
        using var cancellation = new CancellationTokenSource();
        _activeOperationCancellation = cancellation;
        _canCancel = true;
        // While the storage is copied nothing on the stick has changed, so it is simply cancelled.
        ConfigureActions(false, _localizer.T("launcher.wizard.create.working"), false, PrimaryMark.None,
            secondaryText: _localizer.T("launcher.update.progress.cancel"),
            secondaryAction: () =>
            {
                CancelCurrentOperation();
                return Task.CompletedTask;
            },
            showPrimary: false);
        _abortRequested = false;
        _updateRunning = true;
        _updateWriting = false;
        _createTracker = null;
        _lastCreateSpeed = null;
        _lastCreateProgress = null;
        SetBusy(true);
        var hostGuard = _dependencies.PrepareHostForCreation?.Invoke(
            new UsbDriveSnapshot(usbRoot, string.Empty, string.Empty, null, null, true, true));
        OsUpdateResult result;
        try
        {
            var progress = new Progress<OsUpdateProgress>(ShowOsUpdateProgress);
            using var heartbeat = new System.Windows.Forms.Timer { Interval = 1000 };
            heartbeat.Tick += (_, _) =>
            {
                if (_updateRunning && _updateWriting && _lastCreateProgress is { } last) UpdateCreateProgress(last);
            };
            heartbeat.Start();
            result = await updateUsb(usbRoot, image, progress, cancellation.Token);
            heartbeat.Stop();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // What happened to the stick is not known here; a copy that was made is still
            // there, and it is the newest one.
            var saved = FindPendingStorageBackups();
            var pending = saved.Count > 0 ? saved[^1] : null;
            result = new OsUpdateResult(false, null, exception.Message, UsbChanged: true,
                BackupKept: pending is not null, BackupDirectory: pending?.Directory);
        }
        finally
        {
            _updateRunning = false;
            _updateWriting = false;
            _creatingUsb = false;
            _canCancel = false;
            _activeOperationCancellation = null;
            _closeButton.Text = _localizer.T("launcher.close");
            _closeButton.FitWidth();
            SetBusy(false);
            _ = ReleaseLaterAsync(hostGuard, TimeSpan.FromSeconds(8));
        }

        if (result is { Success: true, Provisioning: { Success: true } created })
        {
            // The stick is a newly written one: the page and the start are those of creation.
            ResetUpdateState();
            _existingUsbVerified = false;
            _updateDeclined = true;
            ShowComplete(created);
            return;
        }

        ShowOsUpdateFailed(result);
    }

    private void ShowOsUpdateProgress(OsUpdateProgress update)
    {
        if (!_updateRunning || _updateStages is null || _pageProgress is null || _pageDetail is null)
        {
            return;
        }

        switch (update.Phase)
        {
            case OsUpdatePhase.Checking:
                _pageDetail.Text = _localizer.T("launcher.update.progress.checking");
                break;
            case OsUpdatePhase.SavingStorage:
                _updateStages.Advance(0);
                _pageDetail.Text = _localizer.T("launcher.update.progress.saving", Args(("percent", Percent(update))));
                _pageProgress.IsIndeterminate = false;
                _pageProgress.Maximum = 1000;
                // The copy to this PC is the first tenth of the bar; the stick takes the rest.
                _pageProgress.Value = Math.Max(_pageProgress.Value, (int)(100 * Fraction(update)));
                break;
            case OsUpdatePhase.WritingUsb:
                EnterWritingPhase();
                _updateStages.Advance(1);
                if (update.Provisioning is { } step) UpdateCreateProgress(step);
                break;
            case OsUpdatePhase.RestoringStorage:
                EnterWritingPhase();
                _updateStages.Advance(2);
                HideTransferStats();
                _lastCreateProgress = null;
                _pageDetail.Text = _localizer.T("launcher.update.progress.restoring", Args(("percent", Percent(update))));
                break;
            case OsUpdatePhase.Complete:
                _updateStages.Advance(3, finished: true);
                _pageProgress.IsIndeterminate = false;
                _pageProgress.Value = _pageProgress.Maximum;
                break;
        }

        static double Fraction(OsUpdateProgress update) =>
            update.BytesTotal <= 0 ? 0 : Math.Clamp(update.BytesDone / (double)update.BytesTotal, 0, 1);

        static string Percent(OsUpdateProgress update) =>
            ((int)Math.Floor(Fraction(update) * 100)).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// From here the provisioner is running: the copy can no longer simply be cancelled, and
    /// stopping is the creation page's "Stop writing", with its question.
    /// </summary>
    private void EnterWritingPhase()
    {
        if (_updateWriting) return;
        _updateWriting = true;
        _canCancel = false;
        _creatingUsb = true;
        if (_pageProgress is not null) _pageProgress.IsIndeterminate = false;
        ConfigureActions(false, _localizer.T("launcher.wizard.create.working"), false, PrimaryMark.None,
            secondaryText: null, showPrimary: false);
        _closeButton.Text = _localizer.T("launcher.wizard.create.abort");
        _closeButton.FitWidth();
        LayoutActionBar();
        SetBusy(true);
    }

    private void ShowOsUpdateFailed(OsUpdateResult result)
    {
        var reached = _updateStages?.Current ?? 0;
        BuildUpdatePage(failed: true);
        _updateStages!.Advance(Math.Max(0, reached));
        _updateStages.Fail();
        _pageProgress!.Visible = false;
        var message = result.ErrorMessageKey is null
            ? result.ErrorMessage ?? _localizer.T("launcher.action.create.error.unknown")
            : _localizer.T(result.ErrorMessageKey,
                result.Provisioning?.ErrorMessageArgs ?? Args(("error", result.ErrorMessage ?? string.Empty)));
        // What matters most to the person, said after what went wrong: where their storage is.
        // The copy of this very update, not whichever copy is oldest.
        var ownCopy = result.BackupKept
            ? FindPendingStorageBackups().FirstOrDefault(backup =>
                string.Equals(backup.Directory, result.BackupDirectory, StringComparison.OrdinalIgnoreCase))
            : null;
        var consequence = _localizer.T(result.StorageOnDrive
            ? "launcher.update.failed.storage_on_drive"
            : ownCopy is not null
            ? "launcher.update.failed.backup_kept"
            : !result.UsbChanged
                ? "launcher.update.failed.unchanged"
                : "launcher.wizard.complete.retry");
        var block = new ErrorBlock(S(RowWidth), _localizer.T("launcher.update.failed.title"), message + " " + consequence)
        {
            Name = "WizardUpdateError", Margin = S(0, 12, 0, 0)
        };
        _statusCard!.Controls.Add(block);
        _pageStatus = block.TitleText;
        _pageDetail = block.DetailText;
        var details = new List<(string, string)>();
        if (result.BackupKept && !string.IsNullOrWhiteSpace(result.BackupDirectory))
        {
            details.Add((_localizer.T("launcher.update.failed.backup_path"), result.BackupDirectory));
        }

        if (!string.IsNullOrWhiteSpace(result.Provisioning?.JournalPath))
        {
            details.Add((_localizer.T("launcher.wizard.create.details_journal"), result.Provisioning.JournalPath));
        }

        if (details.Count > 0) AddDetails(_statusCard, details.ToArray(), offset: 72);
        if (result.StorageOnDrive)
        {
            // The storage is on the stick; what is left is for Windows to show the drive again.
            ConfigureActions(false, _localizer.T("launcher.update.failed.check_again"), true, PrimaryMark.Arrow);
            _updatePrimary = () =>
            {
                ResetUpdateState();
                return ShowHostCheckAsync();
            };
        }
        else if (ownCopy is not null)
        {
            // Restoring is offered, and so is looking at the drive once more: if it turns out
            // to be intact, the copy is dropped there and nothing is restored over it.
            ConfigureActions(false, _localizer.T("launcher.update.failed.restore"), true, PrimaryMark.Arrow,
                secondaryText: _localizer.T("launcher.update.failed.check_again"),
                secondaryAction: () =>
                {
                    ResetUpdateState();
                    _pendingBackupDismissed = false;
                    return ShowHostCheckAsync();
                });
            _updatePrimary = () => BeginRecoveryAsync(ownCopy);
        }
        else if (!result.UsbChanged)
        {
            ConfigureActions(false, _localizer.T("launcher.update.offer.start_current"), true, PrimaryMark.Play);
            _updatePrimary = StartCurrentVersionAsync;
        }
        else
        {
            ConfigureActions(false, _localizer.T("launcher.wizard.complete.start_over"), true, PrimaryMark.None);
            _updatePrimary = () =>
            {
                ResetUpdateState();
                _selectedUsb = null;
                return ShowUsbAsync();
            };
        }

        _updateView = () => ShowOsUpdateFailed(result);
    }
}
