using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

using DexTor.Contracts;
using DexTor.Release;

namespace DexTor.Provisioner;

public interface IPhysicalDiskInventory
{
    Task<PhysicalDiskSnapshot?> GetAsync(int diskNumber, CancellationToken cancellationToken = default);
}

public interface IDiskPartExecutor
{
    Task<(bool Success, string Detail)> ExecuteAsync(string script, CancellationToken cancellationToken = default);
}

public sealed class PowerShellPhysicalDiskInventory : IPhysicalDiskInventory
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<PhysicalDiskSnapshot?> GetAsync(int diskNumber, CancellationToken cancellationToken = default)
    {
        if (diskNumber < 0)
        {
            return null;
        }

        var command = $"$d=Get-Disk -Number {diskNumber} -ErrorAction Stop;" +
            "[pscustomobject]@{DiskNumber=$d.Number;UniqueId=[string]$d.UniqueId;SerialNumber=[string]$d.SerialNumber;" +
            "CapacityBytes=[long]$d.Size;BusType=$d.BusType.ToString();FriendlyName=[string]$d.FriendlyName;" +
            "IsBoot=[bool]$d.IsBoot;IsSystem=[bool]$d.IsSystem;IsReadOnly=[bool]$d.IsReadOnly;IsOffline=[bool]$d.IsOffline}" +
            "|ConvertTo-Json -Compress";
        // The only thing put into the command is the disk number, an integer.
        using var process = Process.Start(SystemTools.PowerShellCommand(command));
        if (process is null)
        {
            return null;
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        return JsonSerializer.Deserialize<PhysicalDiskSnapshot>(output, JsonOptions);
    }
}

public sealed class DiskPartExecutor : IDiskPartExecutor
{
    public async Task<(bool Success, string Detail)> ExecuteAsync(
        string script,
        CancellationToken cancellationToken = default)
    {
        // Not %TEMP%: for this process that is still the user's own folder, where the script
        // could be replaced before diskpart reads it. See ProtectedScriptFile.
        ProtectedScriptFile scriptFile;
        try
        {
            scriptFile = ProtectedScriptFile.Create(script);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (false, $"The diskpart script could not be placed in a protected folder: {exception.Message}");
        }

        using (scriptFile)
        {
            var startInfo = new ProcessStartInfo(SystemTools.DiskPart)
            {
                Arguments = $"/s \"{scriptFile.Path}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (false, "diskpart.exe could not be started.");
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            return (process.ExitCode == 0, string.IsNullOrWhiteSpace(error) ? output : error);
        }
    }
}

/// <summary>Finds the volume on a partition by where the partition starts.</summary>
public interface IDataVolumeLocator
{
    /// <summary>The <c>\\?\Volume{…}\</c> path, or null while Windows has not mounted it.</summary>
    Task<string?> FindAsync(int diskNumber, long partitionOffsetBytes, CancellationToken cancellationToken = default);
}

public sealed class PowerShellDataVolumeLocator : IDataVolumeLocator
{
    public async Task<string?> FindAsync(int diskNumber, long partitionOffsetBytes, CancellationToken cancellationToken = default)
    {
        // By offset, not by number: the offset is what the writer put on disk, while
        // partition numbering is Windows' own bookkeeping.
        var command = $"$ProgressPreference='SilentlyContinue';$p=Get-Partition -DiskNumber {diskNumber} -ErrorAction Stop|Where-Object {{$_.Offset -eq {partitionOffsetBytes}}}|Select-Object -First 1;" +
            @"if($p){$p.AccessPaths|Where-Object {$_ -like '\\?\Volume*'}|Select-Object -First 1}";
        // Two integers - the disk number and the partition offset - and nothing else.
        using var process = Process.Start(SystemTools.PowerShellCommand(command));
        if (process is null) return null;
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode == 0 ? ParseVolumePath(output) : null;
    }

    /// <summary>The first volume path in PowerShell's output, ignoring anything around it.</summary>
    internal static string? ParseVolumePath(string output)
    {
        var path = (output ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => line.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
        return path is null ? null : path.EndsWith('\\') ? path : path + "\\";
    }
}

public sealed class HybridUsbProvisioner(
    IPhysicalDiskInventory diskInventory,
    IDiskPartExecutor diskPartExecutor,
    IHybridDiskWriter hybridDiskWriter,
    Action<UsbProvisioningStage>? stageChanged = null,
    IDataVolumeLocator? volumeLocator = null,
    Action<UsbProvisioningStage, long, long>? bytesChanged = null,
    IVolumeLocker? volumeLocker = null,
    Action<UsbProvisioningJournalEntry>? journal = null,
    ImageSigningKey? signingKey = null,
    string? storageBackupRoot = null)
{
    // The release key, unless a test supplies its own; nothing in the product does.
    private readonly ImageSigningKey _signingKey = signingKey ?? ImageSigningKey.Release;

    private readonly IDataVolumeLocator _volumeLocator = volumeLocator ?? new PowerShellDataVolumeLocator();
    private readonly IVolumeLocker _volumeLocker = volumeLocker ?? new WindowsVolumeLocker();

    private UsbProvisioningStage _stage = UsbProvisioningStage.Validating;

    /// <summary>Reports a stage and remembers it, so a failure can say where it happened.</summary>
    private UsbProvisioningRequest? _journalRequest;

    private void Enter(UsbProvisioningStage stage)
    {
        _stage = stage;
        if (_journalRequest is not null) AppendJournalLine(_journalRequest, $"stage:{stage}");
        stageChanged?.Invoke(stage);
    }

    /// <summary>Releases the volume locks once, whichever path gets there first.</summary>
    private sealed class LockHolder(IDisposable? locks) : IDisposable
    {
        private IDisposable? _locks = locks;

        internal bool Held => _locks is not null;

        public void Dispose()
        {
            _locks?.Dispose();
            _locks = null;
        }
    }

    /// <summary>Bytes moved within a stage, for the stages that take minutes.</summary>
    private Action<long, long>? BytesFor(UsbProvisioningStage stage) =>
        bytesChanged is null ? null : (done, total) => bytesChanged(stage, done, total);

    /// <summary>
    /// How long a device that dropped off the bus is waited for before it is called gone.
    /// </summary>
    /// <remarks>
    /// Long enough for a controller that re-enumerates after <c>clean</c>, short enough
    /// that an operator who has to act is not left watching a progress bar.
    /// </remarks>
    internal static readonly TimeSpan DeviceReturnTimeout = TimeSpan.FromSeconds(20);

    public async Task<UsbProvisioningResult> ExecuteAsync(
        UsbProvisioningRequest request,
        CancellationToken cancellationToken = default)
    {
        var diskChanged = false;
        // Set only once the stick has been marked ready after a verified restore.
        string? confirmedRestoreSha256 = null;
        _journalRequest = request;
        // The first line says which build wrote the journal. No user name: the privacy
        // policy says none is collected, and a failure is diagnosed without it.
        AppendJournalLine(request, $"provisioner {ProvisionerVersion} on {Environment.OSVersion.VersionString}");
        try
        {
            Enter(UsbProvisioningStage.Validating);
            if (!IsAdministrator())
            {
                return Rejected(request, "Administrator privileges are required.");
            }

            var actualDisk = await diskInventory.GetAsync(request.Device.DiskNumber, cancellationToken).ConfigureAwait(false);
            if (actualDisk is null)
            {
                return Rejected(request, "The selected physical disk is no longer available.");
            }

            UsbProvisioningPlanner.ValidateRequest(request, actualDisk);
            // Opened once, proven to be the image the release key's signed statement describes,
            // and held until the end: everything below reads this handle, never the path again.
            using var image = VerifiedImage.Open(
                request.SystemImagePath,
                request.SystemImageStatement,
                request.SystemImageSignature,
                request.ExpectedSystemImageSha256,
                _signingKey,
                BytesFor(UsbProvisioningStage.Validating),
                cancellationToken);
            var payload = InspectVerifiedImage(image);
            ValidateCapacityForPayload(request, actualDisk, payload);
            // An update or a recovery: the copy of Secure Storage is checked here, in full,
            // and held open - nothing is erased for a copy that could not be put back.
            using var keptStorage = OpenKeptStorage(request, actualDisk, payload, cancellationToken);
            if (keptStorage is not null) SaveJournal(request, "storage-backup-verified");
            // The hybrid image lays out its partition table in 512-byte sectors. A stick
            // that presents 4096-byte sectors refuses those writes with an error that names
            // nothing, after the disk has been touched; it is refused here instead, before.
            if (hybridDiskWriter.GetLogicalSectorSize(actualDisk.DiskNumber) is { } sectorSize
                && sectorSize != HybridGptDiskWriter.SectorSize)
            {
                return Rejected(request,
                    $"This USB uses {sectorSize}-byte sectors. The DexTor OS image needs a drive with 512-byte sectors - most ordinary USB sticks; choose another drive.");
            }

            var dataLetter = FindAvailableDriveLetter();
            var plan = UsbProvisioningPlanner.Build(request, actualDisk, dataLetter);
            SaveJournal(request, "validated");

            SaveJournal(request, "disk-change-started");
            diskChanged = true;
            Enter(UsbProvisioningStage.CleaningDisk);
            // Locked volumes let the image replace the old layout in one pass, so the disk
            // is never left without a partition table for Windows to offer to format.
            // Only when a volume refuses is the stick cleared the old way.
            if (actualDisk.IsReadOnly)
            {
                // Cleared before the volumes are locked. Asked afterwards, diskpart waited on
                // the locked volumes: one run spent 10.5 minutes in "removing the old
                // contents" on this one command, for a disk that was not even read-only.
                var cleared = await diskPartExecutor.ExecuteAsync(plan.ClearReadOnlyScript, cancellationToken).ConfigureAwait(false);
                SaveJournal(request, cleared.Success ? "read-only-cleared" : "read-only-clear-failed", cleared.Detail);
            }

            using var lockedVolumes = new LockHolder(_volumeLocker.TryLockVolumesOn(actualDisk.DiskNumber));
            SaveJournal(request, lockedVolumes.Held ? "volumes-locked" : "volumes-not-lockable:clean");
            var prepareScript = PrepareScriptFor(plan, volumesLocked: lockedVolumes.Held);
            // With the volumes locked there is nothing to clean - the image replaces the
            // layout - so diskpart is not asked at all.
            var prepareResult = lockedVolumes.Held
                ? (Success: true, Detail: "volumes locked; the image replaces the layout")
                : await diskPartExecutor.ExecuteAsync(prepareScript, cancellationToken).ConfigureAwait(false);
            if (!prepareResult.Success)
            {
                // A stick that re-enumerates while being cleared is the common case here,
                // and it comes back within seconds. The retry waits for that, by identity:
                // it never proceeds against whatever else may have taken the disk number.
                var recovered = await TryRecoverDeviceAsync(request, cancellationToken).ConfigureAwait(false);
                if (recovered.Presence == UsbDevicePresence.Present)
                {
                    SaveJournal(request, "disk-clean-retry", prepareResult.Detail);
                    Enter(UsbProvisioningStage.CleaningDisk);
                    prepareResult = await diskPartExecutor
                        .ExecuteAsync(prepareScript, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!prepareResult.Success)
                {
                    var failure = UsbFailureClassifier.ClassifyDiskPart(recovered, prepareResult.Detail);
                    SaveJournal(request, "interrupted:disk-clean", $"{failure}: {prepareResult.Detail} | {recovered.Detail}");
                    return new UsbProvisioningResult(
                        request.RequestId,
                        UsbProvisioningStatus.InterruptedAfterDiskChange,
                        UsbFailureClassifier.Describe(
                            failure,
                            "Windows could not clear the selected USB. Reconnect it and try again."),
                        Failure: failure);
                }
            }

            SaveJournal(request, "disk-cleaned");
            if (lockedVolumes.Held)
            {
                // Writing straight over the stick's old layout - possibly one an earlier
                // attempt left half-done - failed on one machine until another tool had
                // reinitialized the disk. The layout is reset to an empty GPT first, in one
                // request, so there is never a table-less disk for Windows to prompt about.
                SaveJournal(request, hybridDiskWriter.TryResetPartitionTable(actualDisk.DiskNumber)
                    ? "layout-reset"
                    : "layout-reset-unavailable");
            }
            Enter(UsbProvisioningStage.WritingSystemImage);
            // Only written here; it is read back with the copy for Windows at the end, so all
            // writing comes first and all checking after (one counter each on step 5).
            var imageLength = image.Length;
            var reportWrite = BytesFor(UsbProvisioningStage.WritingSystemImage);
            async Task<HybridGptLayout> WriteImageAsync()
            {
                await using var source = image.OpenStream();
                return await hybridDiskWriter.WriteAsync(
                    source,
                    actualDisk.DiskNumber,
                    actualDisk.CapacityBytes,
                    reportWrite is null ? null : new InlineProgress<long>(done => reportWrite(done, imageLength)),
                    verify: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            HybridGptLayout layout;
            try
            {
                layout = await WriteImageAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (lockedVolumes.Held
                && exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // Writing over locked volumes is refused on some machines. The stick is
                // then cleared the old way and written once more; only if that fails too
                // does creation stop.
                SaveJournal(request, "locked-write-failed:clean-retry", Describe(exception));
                lockedVolumes.Dispose();
                Enter(UsbProvisioningStage.CleaningDisk);
                var cleanResult = await diskPartExecutor.ExecuteAsync(plan.PrepareDiskScript, cancellationToken).ConfigureAwait(false);
                if (!cleanResult.Success)
                {
                    throw new IOException("Windows could not clear the selected USB after writing over its volumes failed. " + cleanResult.Detail, exception);
                }

                Enter(UsbProvisioningStage.WritingSystemImage);
                layout = await WriteImageAsync().ConfigureAwait(false);
            }

            // The new table is on disk and Windows has re-read it; the old volumes are gone.
            lockedVolumes.Dispose();
            SaveJournal(request, "hybrid-image-written");
            plan = UsbProvisioningPlanner.Build(request, actualDisk, dataLetter, layout.DataPartitionEntryIndex);
            Enter(UsbProvisioningStage.FormattingDataVolume);
            var formatResult = await FormatDataPartitionAsync(request, plan.FormatDataPartitionScript, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!formatResult.Success)
            {
                var probe = await UsbDeviceAvailability
                    .ProbeAsync(diskInventory, request.Device, cancellationToken)
                    .ConfigureAwait(false);
                var failure = UsbFailureClassifier.ClassifyDiskPart(probe, formatResult.Detail);
                SaveJournal(request, "interrupted:data-format", $"{failure}: {formatResult.Detail} | {probe.Detail}");
                return new UsbProvisioningResult(
                    request.RequestId,
                    UsbProvisioningStatus.InterruptedAfterDiskChange,
                    UsbFailureClassifier.Describe(
                        failure,
                        "Windows could not create the DexTor data volume. Reconnect the USB and retry creation."),
                    Failure: failure);
            }

            SaveJournal(request, "data-partition-ready");
            // Everything is written through the volume's own path, with no drive letter:
            // a letter makes Explorer and AutoPlay open windows on a half-written drive.
            // The letter is given once, at the very end.
            Enter(UsbProvisioningStage.WaitingForDataVolume);
            var dataRoot = await WaitForVolumePathAsync(
                actualDisk.DiskNumber,
                checked((long)layout.DataPartitionFirstLba * HybridGptDiskWriter.SectorSize),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await WaitForDataVolumeAsync(dataRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
            CopyPayload(request, image, dataRoot, Enter, cancellationToken, BytesFor(UsbProvisioningStage.CopyingWindowsImage),
                BytesFor(UsbProvisioningStage.CreatingPrivateStorage));
            // Restore, read-back, the check of everything written, and only then "ready" -
            // in that order, in one place (StorageRestorer.RestoreVerifyAndMarkReadyAsync).
            var (verification, restoredSha256) = await StorageRestorer.RestoreVerifyAndMarkReadyAsync(
                request,
                dataRoot,
                keptStorage,
                async () =>
                {
                    if (keptStorage is not null) SaveJournal(request, "storage-restored");
                    SaveJournal(request, "verifying-usb");
                    Enter(UsbProvisioningStage.Verifying);
                    // One check of everything written, read from the stick itself: the raw boot image
                    // first, then the copy for Windows - twice the image size on one counter.
                    var reportCheck = BytesFor(UsbProvisioningStage.Verifying);
                    // The image is hashed again while it is compared, and the copy for Windows is held
                    // to the same signed digest - the one computed here, not the one the request names.
                    await using (var written = image.OpenStream())
                    {
                        await hybridDiskWriter.VerifyAsync(
                            written,
                            actualDisk.DiskNumber,
                            image.Sha256,
                            reportCheck is null ? null : new InlineProgress<long>(done => reportCheck(done, imageLength * 2)),
                            cancellationToken).ConfigureAwait(false);
                    }

                    var checkedPayload = UsbPayloadVerifier.Verify(
                        dataRoot,
                        Convert.ToHexString(image.Sha256),
                        request.DataImageSizeBytes,
                        reportCheck is null ? null : (done, _) => reportCheck(imageLength + done, imageLength * 2),
                        cancellationToken);
                    var finalDisk = await diskInventory.GetAsync(request.Device.DiskNumber, cancellationToken).ConfigureAwait(false);
                    if (finalDisk is null)
                    {
                        throw new IOException("The USB was disconnected during final verification.");
                    }

                    UsbProvisioningPlanner.ValidateRequest(request, finalDisk);
                    return checkedPayload;
                },
                Enter,
                BytesFor(UsbProvisioningStage.RestoringPrivateStorage),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            // From here the stick says "ready" and names the copy its storage came from: whatever
            // fails below, the result still carries the hash, so the copy is known to be redundant.
            confirmedRestoreSha256 = restoredSha256;
            HideServiceDirectory(dataRoot);

            // Only now, with the drive complete and its service folder hidden, does it get
            // a letter - so the one window Windows may open shows an ordinary drive.
            var letterResult = await FormatDataPartitionAsync(request, plan.FinalizeDataPartitionScript, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!letterResult.Success)
            {
                SaveJournal(request, "interrupted:assign-letter", letterResult.Detail);
                return new UsbProvisioningResult(
                    request.RequestId,
                    UsbProvisioningStatus.InterruptedAfterDiskChange,
                    "The DexTor USB was written and verified, but Windows did not give it a drive letter. Reconnect the USB.",
                    RestoredStorageSha256: confirmedRestoreSha256);
            }

            var letterRoot = $"{plan.DataDriveLetter}:\\";
            await WaitForDataVolumeAsync(letterRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
            SaveJournal(request, "complete");
            Enter(UsbProvisioningStage.Complete);
            return new UsbProvisioningResult(
                request.RequestId,
                UsbProvisioningStatus.Complete,
                "DexTor USB was created and verified.",
                letterRoot,
                Rebase(verification.SystemImagePath, dataRoot, letterRoot),
                Rebase(verification.DataImagePath, dataRoot, letterRoot),
                verification.SystemImageSha256,
                RestoredStorageSha256: confirmedRestoreSha256);
        }
        catch (OperationCanceledException)
        {
            SaveJournal(request, diskChanged ? "interrupted:cancelled" : "cancelled-before-disk-change");
            return new UsbProvisioningResult(
                request.RequestId,
                diskChanged
                    ? UsbProvisioningStatus.InterruptedAfterDiskChange
                    : UsbProvisioningStatus.FailedBeforeDiskChange,
                "USB creation was cancelled.",
                RestoredStorageSha256: confirmedRestoreSha256,
                DiskUnchanged: !diskChanged);
        }
        catch (Exception exception)
        {
            // Before reporting, ask what the device is doing now. "The device is not
            // ready." on its own tells the operator nothing they can act on; whether the
            // stick is gone, still there, or swapped for another one does.
            var failure = ClassifyByKind(exception)
                ?? UsbFailureClassifier.Classify(
                    await ProbeQuietlyAsync(request, cancellationToken).ConfigureAwait(false),
                    exception);
            SaveJournal(request, diskChanged ? "interrupted:error" : "failed-before-disk-change", $"{failure} at {_stage}: {Describe(exception)}");
            if (diskChanged && exception is ImageAuthenticityException)
            {
                // What reached the stick is not known to be the signed image. Its partition table
                // is replaced with an empty one, so the stick is not left looking like DexTor OS.
                SaveJournal(request, hybridDiskWriter.TryResetPartitionTable(request.Device.DiskNumber)
                    ? "unverified-image:layout-reset"
                    : "unverified-image:layout-reset-unavailable");
            }

            return new UsbProvisioningResult(
                request.RequestId,
                diskChanged
                    ? UsbProvisioningStatus.InterruptedAfterDiskChange
                    : UsbProvisioningStatus.FailedBeforeDiskChange,
                UsbFailureClassifier.Describe(failure, $"{exception.Message} ({_stage})"),
                Failure: failure,
                Diagnostic: $"{failure} at {_stage}: {Describe(exception)}",
                FailureOffsetBytes: UsbFailureClassifier.FindDiskWrite(exception)?.Offset,
                RestoredStorageSha256: confirmedRestoreSha256,
                DiskUnchanged: !diskChanged);
        }
    }

    /// <summary>
    /// The failures that are known by what was thrown, whatever the device is doing; null
    /// for everything that is classified by asking the device.
    /// </summary>
    internal static UsbProvisioningFailure? ClassifyByKind(Exception exception) => exception switch
    {
        LiveImageBootAssetException => UsbProvisioningFailure.LiveImageBootAssets,
        ImageAuthenticityException => UsbProvisioningFailure.ImageNotAuthentic,
        StorageRestoreException => UsbProvisioningFailure.StorageRestoreFailed,
        StorageBackupException => UsbProvisioningFailure.StorageBackupInvalid,
        StorageDoesNotFitException => UsbProvisioningFailure.StorageDoesNotFit,
        _ => null
    };

    /// <summary>
    /// The verified copy of Secure Storage this request keeps, or null for a new stick. Refuses
    /// a storage that does not fit beside the new image - before the disk is changed.
    /// </summary>
    private RestorableStorage? OpenKeptStorage(
        UsbProvisioningRequest request,
        PhysicalDiskSnapshot disk,
        IsoBootPayloadInfo payload,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.StorageBackupManifestPath)
            && string.IsNullOrWhiteSpace(request.StorageBackupManifestSha256))
        {
            return null;
        }

        if (!UsbProvisioningCapacity.FitsDataImageSize(disk.CapacityBytes, payload.IsoSizeBytes, request.DataImageSizeBytes))
        {
            throw new StorageDoesNotFitException();
        }

        return StorageRestorer.Open(request, storageBackupRoot, BytesFor(UsbProvisioningStage.Validating), cancellationToken);
    }

    /// <summary>
    /// Everything about an exception that tells a support engineer where it came from: a
    /// bare "Incorrect function." from one PC said nothing about which call made it.
    /// </summary>
    internal static string Describe(Exception exception)
    {
        var inner = exception;
        while (inner.InnerException is not null) inner = inner.InnerException;
        var frames = (inner.StackTrace ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(6);
        var win32 = inner is System.ComponentModel.Win32Exception native ? $" win32={native.NativeErrorCode}" : string.Empty;
        return $"{inner.GetType().FullName} hresult=0x{inner.HResult:X8}{win32}: {inner.Message} | {string.Join(" | ", frames)}";
    }

    /// <summary>
    /// With the disk's volumes locked the image replaces the old layout directly and the
    /// stick is not cleaned; only without that lock is <c>clean</c> needed.
    /// </summary>
    internal static string PrepareScriptFor(UsbProvisioningPlan plan, bool volumesLocked) =>
        volumesLocked ? plan.ClearReadOnlyScript : plan.PrepareDiskScript;

    /// <summary>The same file seen through the drive letter instead of the volume path.</summary>
    internal static string Rebase(string path, string fromRoot, string toRoot) =>
        path.StartsWith(fromRoot, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(toRoot, path[fromRoot.Length..].TrimStart('\\'))
            : path;

    /// <summary>Waits for Windows to mount the freshly formatted partition as a volume.</summary>
    internal async Task<string> WaitForVolumePathAsync(
        int diskNumber,
        long partitionOffsetBytes,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int maxAttempts = 60,
        CancellationToken cancellationToken = default)
    {
        delay ??= Task.Delay;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _volumeLocator.FindAsync(diskNumber, partitionOffsetBytes, cancellationToken).ConfigureAwait(false) is { } path)
            {
                return path;
            }

            if (attempt + 1 < maxAttempts)
            {
                await delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException("Windows did not finish mounting the DexTor data volume. Keep the USB connected and retry creation.");
    }

    internal static string ProvisionerVersion { get; } =
        (typeof(HybridUsbProvisioner).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "unknown").Split('+')[0];

    /// <summary>How many times the new data partition is formatted before giving up.</summary>
    internal const int DataFormatAttempts = 4;

    /// <summary>
    /// Formats the data partition, retrying while the same device is still attached.
    /// </summary>
    /// <remarks>
    /// Right after the raw image is written, Windows may still be re-reading the new
    /// partition table: <c>select partition</c> or <c>format</c> then fails although
    /// nothing is wrong with the stick, and a moment later the same script succeeds.
    /// That transient failure was reported as "Windows could not create the DexTor data
    /// volume". Each retry rescans first and runs only against the device identified at
    /// the start; a stick that left or was swapped ends the attempts at once. The output
    /// of every attempt is kept for the journal.
    /// </remarks>
    internal async Task<(bool Success, string Detail)> FormatDataPartitionAsync(
        UsbProvisioningRequest request,
        string script,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default)
    {
        delay ??= Task.Delay;
        var attempts = new List<string>();
        for (var attempt = 1; attempt <= DataFormatAttempts; attempt++)
        {
            var result = await diskPartExecutor.ExecuteAsync(script, cancellationToken).ConfigureAwait(false);
            if (result.Success)
            {
                if (attempt > 1)
                {
                    SaveJournal(request, "data-format-recovered", string.Join(" | ", attempts));
                }
                return result;
            }

            attempts.Add($"attempt {attempt}: {Condense(result.Detail)}");
            if (attempt == DataFormatAttempts) break;
            var probe = await TryRecoverDeviceAsync(request, cancellationToken).ConfigureAwait(false);
            if (probe.Presence != UsbDevicePresence.Present) break;
            Enter(UsbProvisioningStage.WaitingForDataVolume);
            await delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken).ConfigureAwait(false);
            Enter(UsbProvisioningStage.FormattingDataVolume);
        }

        return (false, string.Join(" | ", attempts));
    }

    private static string Condense(string detail)
    {
        var lines = (detail ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0 && !line.StartsWith("Microsoft DiskPart", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("Copyright", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("On computer:", StringComparison.OrdinalIgnoreCase))
            .TakeLast(6);
        return string.Join(" / ", lines);
    }

    /// <summary>
    /// Hides the DexTor folder, so the drive looks like an ordinary one in Explorer.
    /// </summary>
    /// <remarks>
    /// Hidden and System together keep it out of view even for someone who shows hidden
    /// files, while the launcher, the guest and a direct boot still open it by path. Not
    /// being able to set the attributes costs looks, not function, so it never fails the
    /// creation that has already been verified.
    /// </remarks>
    internal static void HideServiceDirectory(string dataRoot)
    {
        try
        {
            var directory = new DirectoryInfo(Path.Combine(dataRoot, "DEXTOR"));
            if (!directory.Exists) return;
            directory.Attributes |= FileAttributes.Hidden | FileAttributes.System;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Cosmetic only; see the remarks.
        }
    }

    /// <summary>
    /// Waits briefly for the chosen device to come back, reporting the wait to the UI.
    /// </summary>
    internal async Task<UsbDeviceProbe> TryRecoverDeviceAsync(
        UsbProvisioningRequest request,
        CancellationToken cancellationToken)
    {
        var probe = await UsbDeviceAvailability
            .ProbeAsync(diskInventory, request.Device, cancellationToken)
            .ConfigureAwait(false);
        if (probe.Presence != UsbDevicePresence.Absent)
        {
            return probe;
        }

        return await UsbDeviceAvailability.WaitForReturnAsync(
            diskInventory,
            request.Device,
            DeviceReturnTimeout,
            onWaiting: () => Enter(UsbProvisioningStage.WaitingForDevice),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A presence probe that never replaces the failure being reported with its own.
    /// </summary>
    private async Task<UsbDeviceProbe> ProbeQuietlyAsync(
        UsbProvisioningRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await UsbDeviceAvailability
                .ProbeAsync(diskInventory, request.Device, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception probeFailure)
        {
            _ = cancellationToken;
            return new UsbDeviceProbe(UsbDevicePresence.Present, null, probeFailure.Message);
        }
    }

    /// <summary>Checks the boot records and boot files of the held image, before any disk change.</summary>
    internal static IsoBootPayloadInfo InspectVerifiedImage(VerifiedImage image)
    {
        using (var records = image.OpenStream())
        {
            HybridGptDiskWriter.ValidateHybridBootRecords(records);
        }

        using var iso = image.OpenStream();
        return IsoBootPayloadExtractor.Inspect(iso);
    }

    private static void ValidateCapacityForPayload(
        UsbProvisioningRequest request,
        PhysicalDiskSnapshot disk,
        IsoBootPayloadInfo payload)
    {
        const long metadataAllowance = 256L * 1024 * 1024;
        var required = checked(payload.IsoSizeBytes * 2 + request.DataImageSizeBytes + metadataAllowance);
        if (disk.CapacityBytes < required)
        {
            throw new InvalidOperationException("The selected USB has too little space for Direct Boot, Windows launch and private storage.");
        }
    }

    private static void CopyPayload(
        UsbProvisioningRequest request,
        VerifiedImage image,
        string dataRoot,
        Action<UsbProvisioningStage>? stageChanged,
        CancellationToken cancellationToken,
        Action<long, long>? progress = null,
        Action<long, long>? storageProgress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The storage comes first: it takes seconds, and the copy's read-back and the final
        // check then follow each other, so "checking the write" is one stretch at the end.
        var storageDirectory = Path.Combine(dataRoot, "DEXTOR", "storage");
        Directory.CreateDirectory(storageDirectory);
        stageChanged?.Invoke(UsbProvisioningStage.CreatingPrivateStorage);
        // All of it valid data, so NTFS never zero-fills during the VM session - without
        // writing it whole where the privilege allows; see DataImageAllocator.
        DataImageAllocator.Create(
            Path.Combine(storageDirectory, "data.img"),
            request.DataImageSizeBytes,
            storageProgress,
            cancellationToken);

        var systemDirectory = Path.Combine(dataRoot, "DEXTOR", "system", "slot-a");
        Directory.CreateDirectory(systemDirectory);
        stageChanged?.Invoke(UsbProvisioningStage.CopyingWindowsImage);
        var partialSystemImage = Path.Combine(systemDirectory, "system.img.partial");
        var finalSystemImage = Path.Combine(systemDirectory, "system.img");
        // Written past the Windows cache, so each byte counted is on the stick. It is read
        // back, from the stick, by the final check - which gates the "ready" marker - and not
        // a second time here.
        var imageLength = image.Length;
        using (var source = image.OpenStream())
        {
            UnbufferedFile.Copy(source, partialSystemImage, done => progress?.Invoke(done, imageLength), cancellationToken);
        }

        File.Move(partialSystemImage, finalSystemImage, true);
        var metadataDirectory = Path.Combine(dataRoot, "DEXTOR", "metadata");
        Directory.CreateDirectory(metadataDirectory);
        File.WriteAllText(
            Path.Combine(metadataDirectory, "device.json"),
            JsonSerializer.Serialize(new
            {
                state = "verifying",
                format = 3,
                requestId = request.RequestId,
                // The digest computed here from the held file and stated by the signed release
                // signature - not the text the request carried.
                systemImageSha256 = Convert.ToHexStringLower(image.Sha256),
                storageState = "storage_not_initialized"
            }));
    }

    internal static async Task WaitForDataVolumeAsync(
        string dataRoot,
        Func<string, bool>? readinessProbe = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int maxAttempts = 60,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        readinessProbe ??= IsDataVolumeReady;
        delay ??= Task.Delay;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readinessProbe(dataRoot)) return;
            if (attempt + 1 < maxAttempts)
            {
                await delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException("Windows did not finish mounting the DexTor data volume. Keep the USB connected and retry creation.");
    }

    private static bool IsDataVolumeReady(string dataRoot)
    {
        try
        {
            // A volume path has no DriveInfo; whether the root opens and takes a write is
            // the readiness that matters for both kinds of root.
            if (!Directory.Exists(dataRoot)) return false;
            var probe = Path.Combine(dataRoot, $".dextor-mount-{Guid.NewGuid():N}.tmp");
            try
            {
                using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                stream.WriteByte(0x5a);
                DurableFlush.Flush(stream);
                return true;
            }
            finally
            {
                File.Delete(probe);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static char FindAvailableDriveLetter()
    {
        var used = DriveInfo.GetDrives()
            .Select(drive => char.ToUpperInvariant(drive.Name[0]))
            .ToHashSet();
        var available = Enumerable.Range('D', 'Z' - 'D' + 1)
            .Select(value => (char)value)
            .Where(letter => !used.Contains(letter))
            .Reverse()
            .FirstOrDefault();
        if (available == default)
        {
            throw new InvalidOperationException("A temporary drive letter is required.");
        }

        return available;
    }

    private static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>A refusal made here, before the first change to the disk - and said to be so.</summary>
    private static UsbProvisioningResult Rejected(UsbProvisioningRequest request, string message) =>
        new(request.RequestId, UsbProvisioningStatus.Rejected, message, DiskUnchanged: true);

    /// <summary>A line for the journal's log only.</summary>
    /// <remarks>
    /// The journal is not written here. This process is an administrator and the journal
    /// belongs in the user's folder, where a planted link could send such a write anywhere;
    /// each entry is handed to the launcher instead, which writes it with its own rights.
    /// </remarks>
    private void AppendJournalLine(UsbProvisioningRequest request, string line) =>
        Report(new UsbProvisioningJournalEntry(DateTimeOffset.UtcNow, line));

    /// <summary>A step: kept as the journal's last state and added to its log.</summary>
    private void SaveJournal(UsbProvisioningRequest request, string state, string? diagnosticDetail = null) =>
        Report(new UsbProvisioningJournalEntry(
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(diagnosticDetail) ? state : $"{state} {diagnosticDetail.ReplaceLineEndings(" ")}",
            state,
            diagnosticDetail));

    private void Report(UsbProvisioningJournalEntry entry)
    {
        try
        {
            journal?.Invoke(entry);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Diagnostics only; the operation result still reports the authoritative failure.
        }
    }
}
