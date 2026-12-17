using DexTor.Contracts;
using DexTor.Creator;
using DexTor.Qemu;

namespace DexTor.Launcher;

internal enum OsUpdatePhase
{
    Checking,
    SavingStorage,
    WritingUsb,
    RestoringStorage,
    Complete
}

/// <param name="Provisioning">The provisioner's own report while the stick is written; null in the phases before.</param>
internal sealed record OsUpdateProgress(
    OsUpdatePhase Phase,
    long BytesDone = 0,
    long BytesTotal = 0,
    CreatorActionService.CreatorStepProgress? Provisioning = null);

/// <summary>A verified copy of the private storage that is not known to be back on a stick.</summary>
internal sealed record PendingStorageBackup(string ManifestPath, StorageBackupManifest Manifest)
{
    internal string Directory => Path.GetDirectoryName(ManifestPath)!;
}

/// <summary>Why a saved copy is no longer needed, as the stick itself shows it.</summary>
public enum StorageCopyRedundancy
{
    /// <summary>Nothing on the stick says so; the copy stays.</summary>
    None,

    /// <summary>The stick is ready and names this copy as the one its storage was restored from.</summary>
    RestoredToStick,

    /// <summary>
    /// The stick is ready and still carries the provisioning id it had when the copy was made:
    /// it was never erased since, so its storage is the same or newer than the copy.
    /// </summary>
    StickNeverErased
}

/// <param name="UsbChanged">False only where it is established that the stick is as it was.</param>
/// <param name="BackupKept">A verified copy of the storage is still on this PC, at <paramref name="BackupDirectory"/>.</param>
/// <param name="Provisioning">The provisioner's result when it was started; carries the journal and the safety note.</param>
/// <param name="StorageOnDrive">
/// The update did not finish, but the storage is back on the stick and verified, and the stick
/// is marked ready - the copy was removed for that reason.
/// </param>
internal sealed record OsUpdateResult(
    bool Success,
    string? ErrorMessageKey = null,
    string? ErrorMessage = null,
    bool UsbChanged = false,
    bool BackupKept = false,
    string? BackupDirectory = null,
    bool Cancelled = false,
    CreatorActionService.CreateUsbResult? Provisioning = null,
    bool StorageOnDrive = false);

/// <summary>
/// Updates DexTor OS on a stick without losing its private storage: the storage is copied to this
/// PC and verified, the stick is rewritten the usual full way, and the storage is put back.
/// </summary>
/// <remarks>
/// <para>The order is the whole point, and each step gates the next:</para>
/// <list type="number">
/// <item>the stick's session is claimed, so no VM can be using the storage, and <c>data.img</c>
/// is opened without sharing;</item>
/// <item>the physical stick is found again the way creation finds it, by its disk identity;</item>
/// <item>the storage's size must fit beside the new image - refused here, with nothing changed;</item>
/// <item>the copy is made and verified (<see cref="StorageBackupStore.Create"/>); without a
/// verified manifest the provisioner is never started;</item>
/// <item>the provisioner rewrites the stick and restores the copy, and marks the stick ready
/// only when <c>data.img</c> on it hashes to the copy's SHA-256.</item>
/// </list>
/// <para>
/// When a copy may go is decided from evidence, never from the absence of an error. It is
/// deleted when the provisioner reports the restored storage's hash (which it does only after
/// marking the stick ready), when the provisioner itself states that it never changed the disk,
/// or when the stick shows it (<see cref="Redundancy"/>): a ready stick that names the copy, or a
/// ready stick that was never erased since the copy was made. A copy that is kept while the
/// stick is in fact fine is as dangerous as a copy that is lost: restoring it later would put
/// old data over new.
/// </para>
/// <para>
/// Everything that touches a disk or a kernel object is a delegate, so the sequence is tested
/// on temporary files.
/// </para>
/// </remarks>
internal sealed class StorageKeepingUpdate
{
    internal const string DriveNotIdentifiedKey = "launcher.update.error.drive_not_identified";
    internal const string SessionRunningKey = "launcher.update.error.session_running";
    internal const string StorageBusyKey = "launcher.update.error.storage_busy";
    internal const string NoSpaceKey = "launcher.update.error.no_space";
    internal const string BackupFailedKey = "launcher.update.error.backup_failed";
    internal const string CancelledKey = "launcher.update.error.cancelled";
    internal const string UnchangedSafetyKey = "launcher.create.error.safety.unchanged";

    /// <summary>The launcher's backup folder: <see cref="DexTorStorage.StorageBackup"/>.</summary>
    internal required string BackupRoot { get; init; }

    /// <summary>The physical USB disks, as the drive selection lists them.</summary>
    internal required Func<CancellationToken, Task<IReadOnlyList<UsbDriveSnapshot>>> InspectDrives { get; init; }

    /// <summary>Starts the elevated provisioner for a rewrite that keeps a storage.</summary>
    internal required Func<UsbDriveSnapshot, LiveImagePreparationResult, UsbStorageKeep, IProgress<CreatorActionService.CreatorStepProgress>, Task<CreatorActionService.CreateUsbResult>> Provision { get; init; }

    /// <summary>
    /// Claims the stick's VM session for the data image at the given path, as a start of DexTor OS
    /// does; throws when a VM owns it. Disposed when the update ends.
    /// </summary>
    internal required Func<string, IDisposable> AcquireSession { get; init; }

    /// <summary>What the metadata of the stick at a root says; null when it cannot be read.</summary>
    internal Func<string, InstalledOsImage?> ReadInstalled { get; init; } = root => OsUpdateCheck.ReadInstalled(root);

    /// <summary>Opens the stick's data image for reading with no sharing at all.</summary>
    internal Func<string, string, Stream> OpenDataImage { get; init; } =
        (root, relativePath) => UsbPathGuard.Open(root, relativePath, FileAccess.Read, FileShare.None);

    internal StorageBackupOptions? BackupOptions { get; init; }

    /// <summary>
    /// Runs the copying and checking, which take minutes, off the caller's thread. Tests of the
    /// wizard run it inline: they have no message loop for a continuation to come back to.
    /// </summary>
    internal Func<Func<object>, CancellationToken, Task<object>> RunInBackground { get; init; } =
        (work, cancellationToken) => Task.Run(work, cancellationToken);

    /// <summary>Every copy that is verified and not known to be restored, oldest first.</summary>
    internal IReadOnlyList<PendingStorageBackup> FindPending() =>
        StorageBackupStore.FindPending(BackupRoot)
            .Select(item => new PendingStorageBackup(item.ManifestPath, item.Manifest))
            .ToArray();

    /// <summary>Deletes one copy for good. Only on the person's explicit request, or on evidence that it is redundant.</summary>
    internal bool Delete(PendingStorageBackup backup) => StorageBackupStore.Delete(BackupRoot, backup.Manifest.Id);

    /// <summary>
    /// Whether what a stick's metadata says makes a copy redundant. Only a stick that passed
    /// its final verification is evidence of anything.
    /// </summary>
    internal static StorageCopyRedundancy Redundancy(StorageBackupManifest copy, InstalledOsImage? stick)
    {
        if (stick is not { IsReady: true })
        {
            return StorageCopyRedundancy.None;
        }

        if (string.Equals(stick.RestoredFromBackupId, copy.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(stick.RestoredStorageSha256, copy.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return StorageCopyRedundancy.RestoredToStick;
        }

        // Every provisioning run writes a new request id; the time it was verified is compared
        // as well where both sides have it. A stick without an id proves nothing.
        if (copy.Source is { RequestId: { Length: > 0 } copiedFrom }
            && string.Equals(copiedFrom, stick.RequestId, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(copy.Source.VerifiedUtc)
                || string.IsNullOrEmpty(stick.VerifiedUtc)
                || string.Equals(copy.Source.VerifiedUtc, stick.VerifiedUtc, StringComparison.Ordinal)))
        {
            return StorageCopyRedundancy.StickNeverErased;
        }

        return StorageCopyRedundancy.None;
    }

    /// <summary>
    /// Looks at a verified, ready stick and removes every saved copy it proves redundant.
    /// Returns what was found for each copy that was removed.
    /// </summary>
    internal IReadOnlyList<(PendingStorageBackup Backup, StorageCopyRedundancy Reason)> ReconcileWithStick(string usbRoot)
    {
        var removed = new List<(PendingStorageBackup, StorageCopyRedundancy)>();
        InstalledOsImage? stick;
        try
        {
            stick = ReadInstalled(Path.GetFullPath(usbRoot));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return removed;
        }

        foreach (var pending in FindPending())
        {
            var reason = Redundancy(pending.Manifest, stick);
            if (reason != StorageCopyRedundancy.None && Delete(pending))
            {
                removed.Add((pending, reason));
            }
        }

        return removed;
    }

    /// <summary>Whether the drive at a root is a ready DexTor stick - one that holds a storage of its own.</summary>
    internal bool HoldsStorage(string? usbRoot)
    {
        if (string.IsNullOrWhiteSpace(usbRoot)) return false;
        try
        {
            return ReadInstalled(Path.GetFullPath(usbRoot)) is { IsReady: true };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal async Task<OsUpdateResult> UpdateAsync(
        string usbRoot,
        LiveImagePreparationResult image,
        IProgress<OsUpdateProgress> progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(progress);
        progress.Report(new OsUpdateProgress(OsUpdatePhase.Checking));
        if (image is not { Success: true, LocalImagePath: { Length: > 0 } imagePath } || !File.Exists(imagePath))
        {
            return Unchanged("launcher.create.error.release", "No verified DexTor OS image was prepared.");
        }

        string root;
        InstalledOsImage? installed;
        try
        {
            root = Path.GetFullPath(usbRoot);
            installed = ReadInstalled(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Unchanged(DriveNotIdentifiedKey, exception.Message);
        }

        if (installed is not { DataImageRelativePath: { Length: > 0 } dataImageRelativePath }
            || installed.DataImageSizeBytes < UsbProvisioningCapacity.MinimumDataImageBytes)
        {
            return Unchanged(DriveNotIdentifiedKey, "The DexTor USB drive's metadata could not be read.");
        }

        // The same identification creation uses: the physical disk behind the drive letter,
        // by number, unique id and serial. Exactly one disk may answer for this drive.
        UsbDriveSnapshot[] matches;
        try
        {
            matches = (await InspectDrives(cancellationToken).ConfigureAwait(false))
                .Where(drive => drive.PhysicalIdentity is not null && SameRoot(drive.RootPath, root))
                .ToArray();
        }
        catch (OperationCanceledException)
        {
            return Unchanged(CancelledKey, null) with { Cancelled = true };
        }

        if (matches.Length != 1 || !matches[0].CanProvision || string.IsNullOrWhiteSpace(matches[0].PhysicalIdentity!.UniqueId))
        {
            return Unchanged(DriveNotIdentifiedKey, "The physical USB drive behind the DexTor drive could not be identified.");
        }

        var usb = matches[0];
        var identity = usb.PhysicalIdentity!;
        var imageSize = image.SourceSizeBytes > 0 ? image.SourceSizeBytes : new FileInfo(imagePath).Length;
        if (!UsbProvisioningCapacity.FitsDataImageSize(identity.CapacityBytes, imageSize, installed.DataImageSizeBytes))
        {
            return Unchanged(UsbProvisionerClient.StorageDoesNotFitKey, "The kept private storage does not fit beside the new image.");
        }

        IDisposable session;
        try
        {
            session = AcquireSession(Path.Combine(root, dataImageRelativePath));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Whatever kept the claim from being made, nothing has been touched yet.
            return Unchanged(SessionRunningKey, exception.Message);
        }

        try
        {
            StorageBackupResult backup;
            try
            {
                var imageFileName = Path.GetFileName(imagePath);
                var options = new StorageBackupOptions
                {
                    BlockSizeBytes = BackupOptions?.BlockSizeBytes ?? StorageBackupStore.DefaultBlockSizeBytes,
                    FreeSpace = BackupOptions?.FreeSpace,
                    MinimumFreeBytes = BackupOptions?.MinimumFreeBytes ?? new StorageBackupOptions().MinimumFreeBytes,
                    BeforeVerify = BackupOptions?.BeforeVerify,
                    // What a rewrite of the stick always changes; kept so that a stick which
                    // still shows it later proves the copy redundant.
                    Stick = new StorageBackupSource(installed.RequestId, installed.VerifiedUtc)
                };
                backup = (StorageBackupResult)await RunInBackground(() =>
                {
                    // Only folders of copies that were never completed, or are already back on a
                    // stick; a verified copy is never removed here.
                    StorageBackupStore.RemoveFinishedAndUnfinished(BackupRoot);
                    using var source = OpenDataImage(root, dataImageRelativePath);
                    if (source.Length != installed.DataImageSizeBytes)
                    {
                        throw new StorageBackupException(StorageBackupFailure.Io, "The private storage does not have the size the drive's metadata states.");
                    }

                    return StorageBackupStore.Create(
                        source,
                        BackupRoot,
                        new StorageBackupDevice(identity.UniqueId, identity.SerialNumber, identity.CapacityBytes),
                        new StorageBackupImage(imageFileName, ImageVersion.TryParseFromFileName(imageFileName)?.ToString(), image.SourceSha256),
                        new StorageBackupImage(null, installed.Version?.ToString(), installed.Sha256),
                        options,
                        (done, total) => progress.Report(new OsUpdateProgress(OsUpdatePhase.SavingStorage, done, total)),
                        cancellationToken);
                    // The image is closed here: the provisioner needs the volume to itself.
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Unchanged(CancelledKey, null) with { Cancelled = true };
            }
            catch (StorageBackupException exception)
            {
                return Unchanged(exception.Failure == StorageBackupFailure.InsufficientSpace ? NoSpaceKey : BackupFailedKey, exception.Message);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or VmPrelaunchException)
            {
                // The exclusive open was refused, or the stick stopped answering: nothing was changed.
                return Unchanged(StorageBusyKey, exception.Message);
            }

            // A storage of zeros was never created by DexTor OS: there is nothing to put back,
            // and the stick is rewritten with a storage file of the same size.
            var keep = new UsbStorageKeep(backup.LogicalSizeBytes, backup.ManifestPath, backup.ManifestSha256);
            var settled = await ProvisionAndSettleAsync(usb, image, keep, backup.Manifest, progress).ConfigureAwait(false);
            var result = settled.Result;
            if (settled.Restored && result.Success)
            {
                progress.Report(new OsUpdateProgress(OsUpdatePhase.Complete));
                return new OsUpdateResult(true, UsbChanged: true, Provisioning: result);
            }

            var failureKey = result.Success ? UsbProvisionerClient.StorageRestoreFailedKey : result.ErrorMessageKey;
            if (settled.Restored)
            {
                // A step after "ready" failed - the drive letter, usually. The storage is on the stick.
                return new OsUpdateResult(false, failureKey, result.ErrorMessage, UsbChanged: true, Provisioning: result, StorageOnDrive: true);
            }

            if (!settled.BackupKept)
            {
                return new OsUpdateResult(false, failureKey, result.ErrorMessage, UsbChanged: !result.UsbProvenUnchanged, Provisioning: result);
            }

            // The copy is still here. Before the person is told to restore it, the stick is
            // asked: if it is ready and shows that it was never erased, or that it already has
            // this storage back, the copy is the stale one and goes.
            var evidence = ReconcileWithStick(root).FirstOrDefault(item => item.Backup.Manifest.Id == backup.Manifest!.Id).Reason;
            return evidence switch
            {
                StorageCopyRedundancy.StickNeverErased =>
                    new OsUpdateResult(false, failureKey, result.ErrorMessage, UsbChanged: false, Provisioning: result),
                StorageCopyRedundancy.RestoredToStick =>
                    new OsUpdateResult(false, failureKey, result.ErrorMessage, UsbChanged: true, Provisioning: result, StorageOnDrive: true),
                _ => new OsUpdateResult(
                    false, failureKey, result.ErrorMessage, UsbChanged: true,
                    BackupKept: true, BackupDirectory: Path.GetDirectoryName(backup.ManifestPath), Provisioning: result)
            };
        }
        finally
        {
            session.Dispose();
        }
    }

    /// <summary>
    /// Rewrites <paramref name="usb"/> and puts a saved copy back into it. The copy is checked
    /// again first; it is deleted only after a verified restore.
    /// </summary>
    internal async Task<CreatorActionService.CreateUsbResult> RestoreAsync(
        UsbDriveSnapshot usb,
        LiveImagePreparationResult image,
        PendingStorageBackup pending,
        IProgress<CreatorActionService.CreatorStepProgress> progress)
    {
        ArgumentNullException.ThrowIfNull(usb);
        ArgumentNullException.ThrowIfNull(pending);
        var displayPath = string.IsNullOrWhiteSpace(usb.RootPath) ? $"PhysicalDrive{usb.PhysicalIdentity?.DiskNumber}" : usb.RootPath;
        StorageBackupManifest manifest;
        string manifestSha256;
        try
        {
            (manifest, manifestSha256) = ((StorageBackupManifest, string))await RunInBackground(() =>
            {
                var verified = StorageBackupStore.VerifyBackup(pending.Directory, out var hash);
                return (verified, hash);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageBackupException exception)
        {
            return RefusedBeforeWriting(displayPath, UsbProvisionerClient.StorageBackupInvalidKey, exception.Message);
        }

        var imageSize = image.SourceSizeBytes > 0 || string.IsNullOrWhiteSpace(image.LocalImagePath) || !File.Exists(image.LocalImagePath)
            ? image.SourceSizeBytes
            : new FileInfo(image.LocalImagePath).Length;
        if (usb.PhysicalIdentity is not { } identity
            || !UsbProvisioningCapacity.FitsDataImageSize(identity.CapacityBytes, imageSize, manifest.LogicalSizeBytes))
        {
            return RefusedBeforeWriting(displayPath, UsbProvisionerClient.StorageDoesNotFitKey, "The saved private storage does not fit on this drive beside the image.");
        }

        var keep = new UsbStorageKeep(manifest.LogicalSizeBytes, pending.ManifestPath, manifestSha256);
        var updateProgress = new Relay<OsUpdateProgress>(update =>
        {
            if (update.Provisioning is { } step) progress.Report(step);
        });
        // A recovery never drops the copy because "nothing was written": the stick it would
        // have gone to is not known to hold this storage.
        var settled = await ProvisionAndSettleAsync(usb, image, keep, manifest, updateProgress, deleteCopyWhenUsbUnchanged: false).ConfigureAwait(false);
        var result = settled.Result;
        return settled.Restored || !result.Success
            ? result
            : result with
            {
                // Reported complete without the hash of the restored storage: not a restore.
                Success = false,
                ErrorMessageKey = UsbProvisionerClient.StorageRestoreFailedKey,
                ErrorMessage = "The provisioner did not confirm the restored private storage.",
                ErrorStep = CreatorStep.CreateDataImage,
                ErrorSafetyMessageKey = "launcher.create.error.safety.possibly_modified"
            };
    }

    private async Task<(CreatorActionService.CreateUsbResult Result, bool Restored, bool BackupKept)> ProvisionAndSettleAsync(
        UsbDriveSnapshot usb,
        LiveImagePreparationResult image,
        UsbStorageKeep keep,
        StorageBackupManifest? manifest,
        IProgress<OsUpdateProgress> progress,
        bool deleteCopyWhenUsbUnchanged = true)
    {
        progress.Report(new OsUpdateProgress(OsUpdatePhase.WritingUsb));
        var restoringKey = UsbProvisionerClient.StageMessageKey(UsbProvisioningStage.RestoringPrivateStorage);
        var relay = new Relay<CreatorActionService.CreatorStepProgress>(step => progress.Report(new OsUpdateProgress(
            step.MessageKey == restoringKey ? OsUpdatePhase.RestoringStorage : OsUpdatePhase.WritingUsb,
            step.BytesDone,
            step.BytesTotal,
            step)));
        CreatorActionService.CreateUsbResult result;
        try
        {
            result = await Provision(usb, image, keep, relay).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // What the provisioner did before this is not known, so nothing is claimed.
            result = new CreatorActionService.CreateUsbResult(
                false,
                usb.RootPath,
                CreatorActionService.CreateTransaction(),
                exception.Message,
                CreatorStep.FormatUsb,
                "launcher.create.error.provisioning",
                new Dictionary<string, string> { ["error"] = exception.Message },
                ErrorSafetyMessageKey: "launcher.create.error.safety.unknown");
        }

        if (manifest is null)
        {
            // Nothing was kept but the size.
            return (result, result.Success, false);
        }

        // The provisioner reports this hash only after it read the storage back from the stick
        // and marked the stick ready - so it settles the copy even when a later step failed.
        if (string.Equals(result.RestoredStorageSha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                StorageBackupStore.MarkState(keep.BackupManifestPath!, StorageBackupStore.StateRestored);
            }
            catch (IOException)
            {
                // The copy is deleted next either way.
            }

            StorageBackupStore.Delete(BackupRoot, manifest.Id);
            return (result, true, false);
        }

        if (deleteCopyWhenUsbUnchanged && !result.Success && result.UsbProvenUnchanged)
        {
            // Positive evidence that the disk was not changed: the storage on the stick is the
            // current one. A copy kept now would grow stale and later be offered for
            // restoring over newer data.
            StorageBackupStore.Delete(BackupRoot, manifest.Id);
            return (result, false, false);
        }

        return (result, false, true);
    }

    private static bool SameRoot(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                right.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static OsUpdateResult Unchanged(string key, string? message) => new(false, key, message);

    private static CreatorActionService.CreateUsbResult RefusedBeforeWriting(string displayPath, string key, string message) => new(
        false,
        displayPath,
        CreatorActionService.CreateTransaction(),
        message,
        CreatorStep.PrepareRelease,
        key,
        new Dictionary<string, string> { ["error"] = message },
        ErrorSafetyMessageKey: UnchangedSafetyKey,
        UsbProvenUnchanged: true);

    /// <summary>Passes a report on at once, on the reporting thread, in order.</summary>
    private sealed class Relay<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
