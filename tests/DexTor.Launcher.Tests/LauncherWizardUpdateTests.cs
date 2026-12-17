using System.Windows.Forms;

using DexTor.Application;
using DexTor.Contracts;
using DexTor.Creator;
using DexTor.SessionHost;

using FluentAssertions;

using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The wizard's update pages with stand-in dependencies: the offer, starting the current
/// version, the update itself, and a Secure Storage that an interrupted update left on the PC.
/// </summary>
public sealed class LauncherWizardUpdateTests : IDisposable
{
    private const long Gigabyte = 1024L * 1024 * 1024;
    private const long StorageSize = 2 * Gigabyte;
    private const long DiskSize = 32 * Gigabyte;
    private const string UsbRoot = @"E:\";
    private static readonly UsbPhysicalIdentity Identity = new(7, "USB-UNIQUE", "SERIAL-1", DiskSize, "USB", "Test stick", false, false, false);
    private static readonly OsUpdateDecision Available = new(OsUpdateStatus.UpdateAvailable, ImageVersion.TryParse("1.1.49"), ImageVersion.TryParse("1.1.50"));

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "dextor-wizard-update-" + Guid.NewGuid().ToString("N"));
    private readonly string _imagePath;
    private readonly List<string> _started = [];
    private readonly List<string> _calls = [];
    private readonly List<PendingStorageBackup> _restoredCopies = [];
    private const string StickRequestId = "5b0c7d0e-1111-2222-3333-444455556666";

    /// <summary>What the stick's device.json says; a failed rewrite replaces it with a stick that is no longer ready.</summary>
    private InstalledOsImage _installed = new(
        new string('a', 64), ImageVersion.TryParse("1.1.49"), @"DEXTOR\storage\data.img", StorageSize,
        State: "ready", RequestId: StickRequestId, VerifiedUtc: "2026-11-01T10:00:00+00:00");

    public LauncherWizardUpdateTests()
    {
        Directory.CreateDirectory(_temp);
        _imagePath = Path.Combine(_temp, "DextorOS_1_1_50.iso");
        File.WriteAllBytes(_imagePath, new byte[4096]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch (IOException) { }
    }

    private string BackupRoot => Path.Combine(_temp, "DexTor", "storage-backup");

    private string[] BackupFolders() => Directory.Exists(BackupRoot) ? Directory.GetDirectories(BackupRoot) : [];

    private static UsbDriveSnapshot Stick => new(UsbRoot, "DEXTOR", "NTFS", DiskSize, DiskSize / 2, true, true, Identity);

    private LiveImageCacheInspectionResult ReadyImage => new(true, true, _temp, null, _imagePath, new string('b', 64), 2 * Gigabyte);

    /// <summary>The real update sequence over a storage that is a stream and a provisioner that is a delegate.</summary>
    private StorageKeepingUpdate UpdateWith(Func<UsbDriveSnapshot, UsbStorageKeep, CreatorActionService.CreateUsbResult> provision) => new()
    {
        BackupRoot = BackupRoot,
        InspectDrives = _ => Task.FromResult<IReadOnlyList<UsbDriveSnapshot>>([Stick]),
        ReadInstalled = _ => _installed,
        AcquireSession = _ => new Nothing(),
        OpenDataImage = (_, _) => StorageKeepingUpdateTests.SparseImage.WithData(StorageSize).Open(() => { }),
        BackupOptions = new StorageBackupOptions { FreeSpace = _ => long.MaxValue, MinimumFreeBytes = 0 },
        // No message loop in a test: everything completes on the calling thread.
        RunInBackground = (work, _) => Task.FromResult(work()),
        Provision = (usb, _, keep, _) =>
        {
            _calls.Add("provision");
            return Task.FromResult(provision(usb, keep));
        }
    };

    private static CreatorActionService.CreateUsbResult Restored(UsbDriveSnapshot usb, UsbStorageKeep keep) => new(
        true,
        @"F:\",
        new CreatorTransaction(CreatorStep.Complete),
        RestoredStorageSha256: keep.BackupManifestPath is null ? null : StorageBackupStore.ReadManifest(keep.BackupManifestPath).Sha256);

    /// <summary>A rewrite that stopped half-way: the stick is no longer the ready stick it was.</summary>
    private CreatorActionService.CreateUsbResult Broken(UsbDriveSnapshot usb)
    {
        _installed = _installed with { State = "verifying", RequestId = Guid.NewGuid().ToString(), VerifiedUtc = null };
        return new(
            false, usb.RootPath, CreatorActionService.CreateTransaction(), "the drive left the bus", CreatorStep.FormatUsb,
            "launcher.create.error.device.disappeared", ErrorSafetyMessageKey: "launcher.create.error.safety.possibly_modified");
    }

    private LauncherWizardWindow Wizard(
        Func<string, CancellationToken, Task<OsUpdateDecision>>? check = null,
        StorageKeepingUpdate? update = null,
        Func<PendingStorageBackup, bool>? confirmWithoutRestore = null,
        Func<string, bool>? stickHoldsStorage = null,
        Func<PendingStorageBackup, bool>? confirmReplace = null,
        Func<PendingStorageBackup, bool>? confirmDelete = null,
        bool stickPresent = true,
        Func<UsbDriveSnapshot, bool>? confirmErase = null,
        bool wireUpdate = true)
    {
        var basis = LauncherWizardWindowTests.MinimalDependencies();
        update ??= UpdateWith(Restored);
        var window = new LauncherWizardWindow(new KeyLocalizer(), new LauncherWizardDependencies
        {
            RefreshEnvironment = () => Task.FromResult(new LauncherWizardEnvironment(
                new PreflightReport(true, []),
                stickPresent
                    ? new LauncherContext { IsWhpxEnabled = true, IsDexTorUsb = true, DextorRootPath = UsbRoot }
                    : new LauncherContext { IsWhpxEnabled = true })),
            PreparePc = basis.PreparePc,
            RestartWindows = basis.RestartWindows,
            InspectImage = (_, _) => Task.FromResult(ReadyImage),
            PrepareImage = basis.PrepareImage,
            InspectUsbDrives = _ => Task.FromResult<IReadOnlyList<UsbDriveSnapshot>>([Stick]),
            HasEnoughSpace = (_, _) => true,
            ConfirmErase = confirmErase ?? (_ =>
            {
                _calls.Add("confirm-erase");
                return true;
            }),
            CreateUsb = (usb, _) =>
            {
                _calls.Add("create");
                return Task.FromResult(new CreatorActionService.CreateUsbResult(true, usb.RootPath, new CreatorTransaction(CreatorStep.Complete)));
            },
            VerifyDexTorUsb = (_, _, _) => Task.FromResult(new DexTorUsbReadinessResult(stickPresent)),
            StartDexTor = (root, _) =>
            {
                _started.Add(root);
                return Task.CompletedTask;
            },
            StopDexTor = basis.StopDexTor,
            EjectDexTor = basis.EjectDexTor,
            EmergencyStopDexTor = basis.EmergencyStopDexTor,
            IsActiveUsbAvailable = basis.IsActiveUsbAvailable,
            ShowEmergencyNotification = basis.ShowEmergencyNotification,
            GetSessionState = basis.GetSessionState,
            GetSessionError = basis.GetSessionError,
            CheckOsUpdate = check,
            UpdateUsb = wireUpdate ? update.UpdateAsync : null,
            FindPendingStorageBackups = update.FindPending,
            ReconcileStorageBackups = root => update.ReconcileWithStick(root),
            DeleteStorageBackup = update.Delete,
            StickHoldsStorage = stickHoldsStorage,
            ConfirmReplaceStorage = confirmReplace,
            ConfirmDeleteStorageBackup = confirmDelete,
            RestoreStorageToUsb = (usb, image, pending, progress) =>
            {
                _calls.Add("restore");
                _restoredCopies.Add(pending);
                return update.RestoreAsync(usb, image, pending, progress);
            },
            ConfirmCreateWithoutRestore = confirmWithoutRestore
        });
        window.CreateControl();
        return window;
    }

    private static string Primary(Control window) => window.Controls.Find("WizardPrimaryButton", true).Single().Text;

    private static string Secondary(Control window) => window.Controls.Find("WizardBackButton", true).Single().Text;

    private static string AllText(Control root) =>
        string.Join("\n", root.Controls.Cast<Control>().Select(child => child.Text + "\n" + AllText(child)));

    [Fact]
    public async Task ANewerDexTorOsIsOfferedWithBothVersionsAndThePromiseToKeepSecureStorage()
    {
        using var window = Wizard(check: (root, _) =>
        {
            root.Should().Be(UsbRoot);
            return Task.FromResult(Available);
        });

        await window.AdvanceAsync();

        window.CurrentStep.Should().Be(LauncherWizardStep.Complete);
        Primary(window).Should().Be("launcher.update.offer.update");
        Secondary(window).Should().Be("launcher.update.offer.start_current");
        var text = AllText(window);
        text.Should().Contain("launcher.update.offer.title");
        text.Should().Contain("launcher.update.offer.versions 1.1.49 1.1.50");
        text.Should().Contain("launcher.update.offer.storage_kept");
        text.Should().Contain("launcher.update.offer.other_files");
        _started.Should().BeEmpty();
        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AStickWithoutAKnownVersionIsStillOfferedTheNewOne()
    {
        using var window = Wizard(check: (_, _) => Task.FromResult(
            new OsUpdateDecision(OsUpdateStatus.UpdateAvailable, null, ImageVersion.TryParse("1.1.50"))));

        await window.AdvanceAsync();

        // Nothing says the server's image is newer - only that it is another one.
        var text = AllText(window);
        text.Should().Contain("launcher.update.offer.title_different");
        text.Should().Contain("launcher.update.offer.description_different");
        text.Should().Contain("launcher.update.offer.versions_unknown 1.1.50");
        text.Should().NotContain("launcher.update.offer.title\n").And.NotContain("launcher.update.offer.versions ");
        Primary(window).Should().Be("launcher.update.offer.update");
    }

    [Fact]
    public async Task StartCurrentVersionStartsWhatIsOnTheStickAndTouchesNothing()
    {
        using var window = Wizard(check: (_, _) => Task.FromResult(Available));
        await window.AdvanceAsync();

        await window.SecondaryAsync();

        _started.Should().Equal(UsbRoot);
        _calls.Should().BeEmpty();
        BackupFolders().Should().BeEmpty();
    }

    [Theory]
    [InlineData(OsUpdateStatus.CannotCheck)]
    [InlineData(OsUpdateStatus.UpToDate)]
    [InlineData(OsUpdateStatus.NotOffered)]
    public async Task WithoutANewerVersionThePageIsTheOrdinaryReadyPage(OsUpdateStatus status)
    {
        using var window = Wizard(check: (_, _) => Task.FromResult(new OsUpdateDecision(status)));

        await window.AdvanceAsync();

        window.CurrentStep.Should().Be(LauncherWizardStep.Complete);
        Primary(window).Should().Be("launcher.primary_action_start_dextor");
        AllText(window).Should().Contain("launcher.wizard.existing.title").And.NotContain("launcher.update.offer.title");

        await window.AdvanceAsync();
        _started.Should().Equal(UsbRoot);
    }

    [Fact]
    public async Task ACheckThatFailsOfflineShowsNoErrorAndTheOrdinaryReadyPage()
    {
        using var window = Wizard(check: (_, _) => throw new HttpRequestException("no such host"));

        await window.AdvanceAsync();

        Primary(window).Should().Be("launcher.primary_action_start_dextor");
        AllText(window).Should().Contain("launcher.wizard.existing.title").And.NotContain("no such host").And.NotContain("launcher.update.");
    }

    [Fact]
    public async Task ALauncherWithoutTheUpdateWiredInBehavesAsBefore()
    {
        using var window = Wizard(check: (_, _) => Task.FromResult(Available), wireUpdate: false);

        await window.AdvanceAsync();

        Primary(window).Should().Be("launcher.primary_action_start_dextor");
    }

    [Fact]
    public async Task UpdatingSavesTheStorageRewritesTheStickAndDeletesTheCopyOnlyAfterTheVerifiedRestore()
    {
        UsbStorageKeep? kept = null;
        var foldersWhileWriting = 0;
        using var window = Wizard(
            check: (_, _) => Task.FromResult(Available),
            update: UpdateWith((usb, keep) =>
            {
                kept = keep;
                foldersWhileWriting = BackupFolders().Length;
                return Restored(usb, keep);
            }));
        await window.AdvanceAsync();

        await window.AdvanceAsync(); // "Update": the usual image step
        window.CurrentStep.Should().Be(LauncherWizardStep.Image);
        _calls.Should().BeEmpty("nothing is written before the image is ready and confirmed");

        await window.AdvanceAsync(); // the image is verified: the update runs

        _calls.Should().Equal("provision");
        kept!.DataImageSizeBytes.Should().Be(StorageSize);
        kept.BackupManifestPath.Should().NotBeNull();
        foldersWhileWriting.Should().Be(1);
        BackupFolders().Should().BeEmpty("the copy is deleted after the provisioner confirmed the restore");
        window.CurrentStep.Should().Be(LauncherWizardStep.Complete);
        Primary(window).Should().Be("launcher.primary_action_start_dextor");
        _calls.Should().NotContain("confirm-erase", "the offer page is where the person agreed to the update");

        await window.AdvanceAsync();
        _started.Should().ContainSingle("the rewritten stick is started from where it is now").Which.Should().Be(@"F:\");
    }

    [Fact]
    public async Task AnUpdateThatFailsKeepsTheCopySaysSoAndOffersToRestoreIt()
    {
        using var window = Wizard(
            check: (_, _) => Task.FromResult(Available),
            update: UpdateWith((usb, _) => Broken(usb)));
        await window.AdvanceAsync();
        await window.AdvanceAsync();

        await window.AdvanceAsync();

        BackupFolders().Should().ContainSingle("the copy is the only one left");
        window.CurrentStep.Should().Be(LauncherWizardStep.Create);
        var text = AllText(window);
        text.Should().Contain("launcher.update.failed.title");
        text.Should().Contain("launcher.update.failed.backup_kept");
        text.Should().Contain(BackupFolders()[0]);
        Primary(window).Should().Be("launcher.update.failed.restore");
        Secondary(window).Should().Be("launcher.update.failed.check_again", "restoring is never the only thing offered");
        _started.Should().BeEmpty();

        await window.AdvanceAsync(); // "Restore": choose the drive
        window.CurrentStep.Should().Be(LauncherWizardStep.Usb);
        BackupFolders().Should().ContainSingle();
    }

    [Fact]
    public async Task RestoreAfterAFailedUpdateUsesTheCopyOfThatUpdateNotAnOlderOne()
    {
        var older = MakePendingBackup();
        using var window = Wizard(
            check: (_, _) => Task.FromResult(Available),
            update: UpdateWith((usb, _) => Broken(usb)));
        await window.AdvanceAsync();
        Primary(window).Should().Be("launcher.update.pending.restore");
        await window.SecondaryAsync(); // "Not now" for the older copy
        await window.AdvanceAsync();   // "Update"
        await window.AdvanceAsync();   // the image is ready: the update runs and fails
        BackupFolders().Should().HaveCount(2);

        await window.AdvanceAsync(); // "Restore"
        await window.AdvanceAsync(); // the drive is chosen

        var restored = _restoredCopies.Should().ContainSingle().Subject;
        restored.Manifest.Id.Should().NotBe(older.Manifest.Id);
        restored.Manifest.Source!.RequestId.Should().Be(StickRequestId, "it is the copy made by this update");
    }

    [Fact]
    public async Task AFailureAfterTheStorageWasRestoredSaysItIsOnTheDriveAndOffersNoRestore()
    {
        using var window = Wizard(
            check: (_, _) => Task.FromResult(Available),
            update: UpdateWith((usb, keep) => Broken(usb) with
            {
                ErrorMessageKey = "launcher.create.error.provisioning",
                RestoredStorageSha256 = StorageBackupStore.ReadManifest(keep.BackupManifestPath!).Sha256
            }));
        await window.AdvanceAsync();
        await window.AdvanceAsync();

        await window.AdvanceAsync();

        var text = AllText(window);
        text.Should().Contain("launcher.update.failed.storage_on_drive");
        text.Should().NotContain("launcher.update.failed.backup_kept");
        Primary(window).Should().Be("launcher.update.failed.check_again");
        BackupFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task AFailureOfUnknownKindOnAnUntouchedStickDoesNotTellThePersonToRestore()
    {
        // No result came back, but the stick is still the ready stick the copy was made from.
        using var window = Wizard(
            check: (_, _) => Task.FromResult(Available),
            update: UpdateWith((usb, _) => new CreatorActionService.CreateUsbResult(
                false, usb.RootPath, CreatorActionService.CreateTransaction(), "DexTor Provisioner did not return a result.", CreatorStep.PrepareRelease,
                "launcher.create.error.provisioning", ErrorSafetyMessageKey: "launcher.create.error.safety.unknown")));
        await window.AdvanceAsync();
        await window.AdvanceAsync();

        await window.AdvanceAsync();

        var text = AllText(window);
        text.Should().Contain("launcher.update.failed.unchanged");
        text.Should().NotContain("launcher.update.failed.backup_kept");
        Primary(window).Should().Be("launcher.update.offer.start_current");
        BackupFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task AnUpdateTheProvisionerNeverStartedLeavesTheStickStartable()
    {
        using var window = Wizard(
            check: (_, _) => Task.FromResult(Available),
            update: UpdateWith((usb, _) => new CreatorActionService.CreateUsbResult(
                false, usb.RootPath, CreatorActionService.CreateTransaction(), "Administrator confirmation was cancelled.", CreatorStep.PrepareRelease,
                "launcher.create.error.provisioning", ErrorSafetyMessageKey: StorageKeepingUpdate.UnchangedSafetyKey)));
        await window.AdvanceAsync();
        await window.AdvanceAsync();

        await window.AdvanceAsync();

        AllText(window).Should().Contain("launcher.update.failed.unchanged");
        Primary(window).Should().Be("launcher.update.offer.start_current");
        BackupFolders().Should().BeEmpty();

        await window.AdvanceAsync();
        _started.Should().Equal(UsbRoot);
    }

    /// <param name="madeFromRequestId">The provisioning id the stick had when the copy was made; null for a stick that had none.</param>
    private PendingStorageBackup MakePendingBackup(string? madeFromRequestId = null)
    {
        using var source = StorageKeepingUpdateTests.SparseImage.WithData(StorageSize).Open(() => { });
        var backup = StorageBackupStore.Create(
            source, BackupRoot, new StorageBackupDevice(Identity.UniqueId, Identity.SerialNumber, Identity.CapacityBytes),
            options: new StorageBackupOptions
            {
                FreeSpace = _ => long.MaxValue, MinimumFreeBytes = 0,
                Stick = madeFromRequestId is null ? null : new StorageBackupSource(madeFromRequestId, "2026-11-01T10:00:00+00:00")
            });
        return new PendingStorageBackup(backup.ManifestPath!, backup.Manifest!);
    }

    [Fact]
    public async Task AReadyStickThatWasNeverErasedSinceTheCopyWasMadeRemovesTheCopyWithoutAsking()
    {
        // The launcher was killed at the Windows prompt: the copy exists, the stick was never touched.
        var stale = MakePendingBackup(madeFromRequestId: StickRequestId);
        using var window = Wizard(check: (_, _) => Task.FromResult(new OsUpdateDecision(OsUpdateStatus.UpToDate)));

        await window.AdvanceAsync();

        AllText(window).Should().NotContain("launcher.update.pending.title");
        Primary(window).Should().Be("launcher.primary_action_start_dextor");
        Directory.Exists(stale.Directory).Should().BeFalse("restoring it would put old data over the stick's newer storage");
    }

    [Fact]
    public async Task AReadyStickThatNamesTheCopyItWasRestoredFromRemovesTheCopyWithoutAsking()
    {
        // The launcher was killed between the provisioner finishing and the copy being deleted.
        var done = MakePendingBackup(madeFromRequestId: "the-id-before-the-rewrite");
        _installed = _installed with { RestoredFromBackupId = done.Manifest.Id, RestoredStorageSha256 = done.Manifest.Sha256 };
        using var window = Wizard(check: (_, _) => Task.FromResult(new OsUpdateDecision(OsUpdateStatus.UpToDate)));

        await window.AdvanceAsync();

        AllText(window).Should().NotContain("launcher.update.pending.title");
        Directory.Exists(done.Directory).Should().BeFalse();
    }

    [Fact]
    public async Task AStickThatIsNotReadyProvesNothingAndTheCopyIsAnnounced()
    {
        var pending = MakePendingBackup(madeFromRequestId: StickRequestId);
        using var window = Wizard(stickPresent: false);

        await window.AdvanceAsync();

        AllText(window).Should().Contain("launcher.update.pending.title");
        File.Exists(pending.ManifestPath).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoringOverAWorkingStickSaysWhatIsReplacedAndNeedsADeliberateAnswer(bool answer)
    {
        var pending = MakePendingBackup(madeFromRequestId: "another-stick-or-an-earlier-life-of-this-one");
        var asked = 0;
        using var window = Wizard(
            stickHoldsStorage: root => root == UsbRoot,
            confirmReplace: backup =>
            {
                asked++;
                backup.ManifestPath.Should().Be(pending.ManifestPath);
                return answer;
            });
        await window.AdvanceAsync();
        AllText(window).Should().Contain("launcher.update.pending.replace_notice");

        await window.AdvanceAsync(); // restore: the image step
        await window.AdvanceAsync(); // the drive list
        await window.AdvanceAsync(); // the working stick is chosen

        asked.Should().Be(1);
        if (answer)
        {
            _calls.Should().Equal("confirm-erase", "restore", "provision");
        }
        else
        {
            _calls.Should().BeEmpty("without the answer nothing is asked further and nothing is written");
            File.Exists(pending.ManifestPath).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSavedCopyCanBeDeletedOnlyByAnExplicitConfirmedAction(bool answer)
    {
        var pending = MakePendingBackup();
        var asked = 0;
        using var window = Wizard(stickPresent: false, confirmDelete: backup =>
        {
            asked++;
            backup.ManifestPath.Should().Be(pending.ManifestPath);
            return answer;
        });
        await window.AdvanceAsync();
        window.Controls.Find("WizardPendingDelete", true).Should().ContainSingle().Which.Text.Should().Be("launcher.update.pending.delete");

        await window.DeleteSavedStorageAsync();

        asked.Should().Be(1);
        File.Exists(pending.ManifestPath).Should().Be(!answer);
        if (answer)
        {
            AllText(window).Should().NotContain("launcher.update.pending.title");
        }
        else
        {
            AllText(window).Should().Contain("launcher.update.pending.title");
        }
    }

    [Fact]
    public async Task SeveralSavedCopiesAreShownOneByOneAndTheOneOnThePageIsTheOneRestoredOrDeleted()
    {
        var first = MakePendingBackup();
        var second = MakePendingBackup();
        var order = new[] { first, second }.OrderBy(backup => backup.Manifest.CreatedUtc).ToArray();
        PendingStorageBackup? deleted = null;
        using var window = Wizard(stickPresent: false, confirmDelete: backup =>
        {
            deleted = backup;
            return true;
        });
        await window.AdvanceAsync();
        AllText(window).Should().Contain("launcher.update.pending.next 1 2");

        window.ShowNextSavedStorage();
        AllText(window).Should().Contain("launcher.update.pending.next 2 2");
        await window.DeleteSavedStorageAsync();

        deleted!.Manifest.Id.Should().Be(order[1].Manifest.Id, "the copy that was on the page");
        File.Exists(order[0].ManifestPath).Should().BeTrue();
        File.Exists(order[1].ManifestPath).Should().BeFalse();
        AllText(window).Should().Contain("launcher.update.pending.title").And.NotContain("launcher.update.pending.next");

        await window.AdvanceAsync();
        await window.AdvanceAsync();
        await window.AdvanceAsync();
        _restoredCopies.Should().ContainSingle().Which.Manifest.Id.Should().Be(order[0].Manifest.Id);
    }

    [Fact]
    public async Task AStorageSavedByAnInterruptedUpdateIsAnnouncedAtStartBeforeAnythingElse()
    {
        var pending = MakePendingBackup();
        var checks = 0;
        using var window = Wizard(check: (_, _) =>
        {
            checks++;
            return Task.FromResult(Available);
        });

        await window.AdvanceAsync();

        var text = AllText(window);
        text.Should().Contain("launcher.update.pending.title");
        text.Should().Contain("launcher.update.pending.description");
        Primary(window).Should().Be("launcher.update.pending.restore");
        Secondary(window).Should().Be("launcher.update.pending.skip");
        text.Should().Contain("launcher.update.pending.replace_notice", "a working stick is connected and restoring would replace its storage");
        checks.Should().Be(0);
        File.Exists(pending.ManifestPath).Should().BeTrue();
    }

    [Fact]
    public async Task NotNowLeavesTheSavedStorageAloneAndGoesOnAsUsual()
    {
        var pending = MakePendingBackup();
        using var window = Wizard(check: (_, _) => Task.FromResult(new OsUpdateDecision(OsUpdateStatus.UpToDate)));
        await window.AdvanceAsync();

        await window.SecondaryAsync();

        AllText(window).Should().NotContain("launcher.update.pending.title");
        Primary(window).Should().Be("launcher.primary_action_start_dextor");
        File.Exists(pending.ManifestPath).Should().BeTrue("it is neither restored nor deleted");
    }

    [Fact]
    public async Task RestoringASavedStorageGoesThroughDriveSelectionAndEraseConfirmation()
    {
        var pending = MakePendingBackup();
        using var window = Wizard(stickPresent: false);
        await window.AdvanceAsync();
        Primary(window).Should().Be("launcher.update.pending.restore");

        await window.AdvanceAsync(); // restore: the image step
        window.CurrentStep.Should().Be(LauncherWizardStep.Image);
        await window.AdvanceAsync(); // the drive list
        window.CurrentStep.Should().Be(LauncherWizardStep.Usb);
        _calls.Should().BeEmpty();
        await window.AdvanceAsync(); // erase confirmation, then the rewrite with the storage

        _calls.Should().Equal("confirm-erase", "restore", "provision");
        window.CurrentStep.Should().Be(LauncherWizardStep.Complete);
        File.Exists(pending.ManifestPath).Should().BeFalse("it is deleted once it is back on a stick and verified");
    }

    [Fact]
    public async Task ARestoreThatFailsKeepsTheSavedStorage()
    {
        var pending = MakePendingBackup();
        using var window = Wizard(stickPresent: false, update: UpdateWith((usb, _) => Broken(usb)));
        await window.AdvanceAsync();
        await window.AdvanceAsync();
        await window.AdvanceAsync();

        await window.AdvanceAsync();

        window.CurrentStep.Should().Be(LauncherWizardStep.Create);
        AllText(window).Should().Contain("launcher.update.failed.backup_kept");
        File.Exists(pending.ManifestPath).Should().BeTrue();
        StorageBackupStore.VerifyBackup(pending.Directory).Sha256.Should().Be(pending.Manifest.Sha256);

        await window.AdvanceAsync(); // "Start again": still a restore, back at the drive list
        window.CurrentStep.Should().Be(LauncherWizardStep.Usb);
        await window.AdvanceAsync();
        _calls.Count(call => call == "restore").Should().Be(2, "trying again restores, it does not create a drive without the storage");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatingAFreshDriveWhileAStorageIsSavedNeedsAnExplicitAnswer(bool answer)
    {
        var pending = MakePendingBackup();
        var asked = 0;
        using var window = Wizard(stickPresent: false, confirmWithoutRestore: backup =>
        {
            asked++;
            backup.ManifestPath.Should().Be(pending.ManifestPath);
            return answer;
        });
        await window.AdvanceAsync();
        await window.SecondaryAsync(); // "Not now"
        window.CurrentStep.Should().Be(LauncherWizardStep.HostCheck);
        await window.AdvanceAsync();
        await window.AdvanceAsync();
        window.CurrentStep.Should().Be(LauncherWizardStep.Usb);

        await window.AdvanceAsync();

        asked.Should().Be(1);
        if (answer)
        {
            _calls.Should().Equal("confirm-erase", "create");
            window.CurrentStep.Should().Be(LauncherWizardStep.Complete);
        }
        else
        {
            _calls.Should().BeEmpty("neither the erase question nor the write follows a refusal");
            window.CurrentStep.Should().Be(LauncherWizardStep.Usb);
        }

        File.Exists(pending.ManifestPath).Should().BeTrue("creating a fresh drive never deletes the saved storage");
    }

    [Fact]
    public async Task AnOrdinaryCreateWithNothingSavedAsksNothingNew()
    {
        var asked = 0;
        using var window = Wizard(stickPresent: false, confirmWithoutRestore: _ =>
        {
            asked++;
            return true;
        });

        await window.AdvanceAsync();
        await window.AdvanceAsync();
        await window.AdvanceAsync();
        await window.AdvanceAsync();

        asked.Should().Be(0);
        _calls.Should().Equal("confirm-erase", "create");
        window.CurrentStep.Should().Be(LauncherWizardStep.Complete);
    }

    [Fact]
    public async Task TheOfferPageFollowsALanguageChange()
    {
        var localizer = new Localizer("en");
        var basis = LauncherWizardWindowTests.MinimalDependencies();
        using var window = new LauncherWizardWindow(localizer, new LauncherWizardDependencies
        {
            RefreshEnvironment = () => Task.FromResult(new LauncherWizardEnvironment(
                new PreflightReport(true, []),
                new LauncherContext { IsWhpxEnabled = true, IsDexTorUsb = true, DextorRootPath = UsbRoot })),
            PreparePc = basis.PreparePc,
            RestartWindows = basis.RestartWindows,
            InspectImage = basis.InspectImage,
            PrepareImage = basis.PrepareImage,
            InspectUsbDrives = basis.InspectUsbDrives,
            HasEnoughSpace = basis.HasEnoughSpace,
            ConfirmErase = basis.ConfirmErase,
            CreateUsb = basis.CreateUsb,
            VerifyDexTorUsb = (_, _, _) => Task.FromResult(new DexTorUsbReadinessResult(true)),
            StartDexTor = basis.StartDexTor,
            StopDexTor = basis.StopDexTor,
            EjectDexTor = basis.EjectDexTor,
            EmergencyStopDexTor = basis.EmergencyStopDexTor,
            IsActiveUsbAvailable = basis.IsActiveUsbAvailable,
            ShowEmergencyNotification = basis.ShowEmergencyNotification,
            GetSessionState = basis.GetSessionState,
            GetSessionError = basis.GetSessionError,
            CheckOsUpdate = (_, _) => Task.FromResult(Available),
            UpdateUsb = UpdateWith(Restored).UpdateAsync
        });
        window.CreateControl();
        await window.AdvanceAsync();
        Primary(window).Should().Be("Update");
        AllText(window).Should().Contain("DexTor OS 1.1.49 → 1.1.50").And.Contain("Private storage is kept");

        typeof(LauncherWizardWindow)
            .GetMethod("ChangeLanguage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(window, ["de"]);

        Primary(window).Should().Be("Aktualisieren");
        Secondary(window).Should().Be("Aktuelle Version starten");
        AllText(window).Should().Contain("Ein neueres DexTor OS ist verfügbar");
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class KeyLocalizer : ILocalizer
    {
        public string T(string key, IReadOnlyDictionary<string, string>? args = null) =>
            args is null || args.Count == 0 ? key : key + " " + string.Join(" ", args.Values);

        public bool TryGetLanguage(out string language)
        {
            language = "en";
            return true;
        }
    }
}
