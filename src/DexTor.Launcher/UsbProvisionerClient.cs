using System.Diagnostics;

using DexTor.Contracts;
using DexTor.Creator;

namespace DexTor.Launcher;

/// <summary>
/// The Secure Storage a rewrite of the stick keeps: its exact size, and the verified copy to put
/// back - null when the storage was never created, so only the size is kept.
/// </summary>
/// <param name="BackupManifestSha256">
/// SHA-256 of the manifest bytes that were verified - returned by the verification itself, not
/// taken from whatever is at the path when the provisioner is started.
/// </param>
internal sealed record UsbStorageKeep(long DataImageSizeBytes, string? BackupManifestPath, string? BackupManifestSha256 = null);

internal static class UsbProvisionerClient
{
    public static async Task<CreatorActionService.CreateUsbResult> CreateAsync(
        UsbDriveSnapshot usb,
        string systemImagePath,
        string systemImageSha256,
        IProgress<CreatorActionService.CreatorStepProgress> progress,
        string? systemImageStatement = null,
        string? systemImageSignature = null,
        UsbStorageKeep? keep = null)
    {
        var transaction = CreatorActionService.CreateTransaction();
        if (usb.PhysicalIdentity is not { } identity)
        {
            return Failure("The selected USB has no physical device identity.", "USB");
        }

        var displayPath = !string.IsNullOrWhiteSpace(usb.RootPath)
            ? usb.RootPath
            : $"PhysicalDrive{identity.DiskNumber}";
        if (!File.Exists(systemImagePath))
        {
            return Failure("The verified DexTor OS image is missing.", displayPath, "launcher.create.error.release");
        }

        long dataImageSize;
        string? backupManifestSha256 = null;
        if (keep is not null)
        {
            // The storage keeps its exact size: the file that comes back is the file that was
            // there. Whether it still fits beside the new image is settled here, before the
            // Windows prompt, and once more by the provisioner before it changes the disk.
            dataImageSize = keep.DataImageSizeBytes;
            if (!UsbProvisioningCapacity.FitsDataImageSize(identity.CapacityBytes, new FileInfo(systemImagePath).Length, dataImageSize))
            {
                return Failure(
                    "The USB drive has too little space for the new DexTor OS image and the Secure Storage that is kept.",
                    displayPath,
                    StorageDoesNotFitKey);
            }

            if (keep.BackupManifestPath is not null)
            {
                // The hash of the manifest as it was verified in memory. The file is not read
                // again here: what is on disk now is the provisioner's to check against this.
                if (keep.BackupManifestSha256 is not { Length: 64 } verifiedManifestSha256)
                {
                    return Failure("The saved private storage was not verified.", displayPath, StorageBackupInvalidKey);
                }

                backupManifestSha256 = verifiedManifestSha256;
            }
        }
        else if (!UsbProvisioningCapacity.TryCalculateDataImageSize(
                identity.CapacityBytes,
                new FileInfo(systemImagePath).Length,
                out dataImageSize))
        {
            return Failure("The selected USB does not have enough capacity for DexTor OS.", displayPath);
        }

        var imageFileName = Path.GetFileName(systemImagePath);
        var request = new UsbProvisioningRequest(
            Guid.NewGuid(),
            identity,
            systemImagePath,
            systemImageSha256,
            dataImageSize,
            true,
            systemImageSignature,
            // Recorded on the stick so a later start can tell whether the server has a newer one.
            SystemImageVersion: ImageVersion.TryParseFromFileName(imageFileName)?.ToString(),
            SystemImageFileName: ImageFileName.IsAcceptable(imageFileName) ? imageFileName : null,
            StorageBackupManifestPath: keep?.BackupManifestPath,
            StorageBackupManifestSha256: backupManifestSha256,
            SystemImageStatement: systemImageStatement);
        var tempDirectory = Path.Combine(DexTorStorage.Provisioning, request.RequestId.ToString("N"));
        var requestPath = Path.Combine(tempDirectory, "request.json");
        var cancelPath = Path.Combine(tempDirectory, "cancel");
        // The journal lives in the launcher user's own temporary folder, whoever the
        // elevated process runs as, so it is where the person at the screen will look.
        var journalPath = Path.Combine(JournalDirectory, $"{request.RequestId:N}.log");
        try
        {
            Directory.CreateDirectory(tempDirectory);
            // The elevated provisioner accepts the request only if it hashes to what its command
            // line says, and the command line is fixed when Windows shows its prompt: a request
            // file swapped while the prompt is up is refused.
            var requestBytes = System.Text.Encoding.UTF8.GetBytes(UsbProvisioningSerializer.SerializeRequest(request));
            await File.WriteAllBytesAsync(requestPath, requestBytes);
            var requestSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(requestBytes));
            // Created before elevation is asked for, so the provisioner finds it waiting.
            await using var pipe = ProvisionerPipeServer.Create(request.RequestId);
            progress.Report(new CreatorActionService.CreatorStepProgress(CreatorStep.FormatUsb, CreatorActionService.CreatorStepStatus.Info));
            s_cancelRequested = false;
            s_activeCancelPath = cancelPath;
            using var process = Process.Start(BuildStartInfo(requestPath, requestSha256, pipe.Name, cancelPath: cancelPath));
            if (process is null)
            {
                return Failure("DexTor Provisioner could not be started.", displayPath);
            }

            var outcome = await MonitorAsync(process, pipe, request.RequestId, journalPath, progress);
            var reachedStage = outcome.ReachedStage;
            var result = outcome.Result;
            if (result is null)
            {
                // The provisioner is gone and left no result. What it did before that is
                // not known here, so it is not claimed: an unheard-of outcome after the
                // elevated process started is never reported as "nothing was written".
                return Failure(
                    "DexTor Provisioner did not return a result.",
                    displayPath,
                    errorSafetyMessageKey: SafetyKeyForLostOutcome(reachedStage)) with { JournalPath = journalPath };
            }

            if (!result.Success)
            {
                RecordDiagnostic(journalPath, result.Diagnostic);
                var failure = BuildProvisioningFailure(result, displayPath, transaction) with { JournalPath = journalPath };
                return s_cancelRequested ? AsCancelled(failure) : failure;
            }

            progress.Report(new CreatorActionService.CreatorStepProgress(CreatorStep.Complete, CreatorActionService.CreatorStepStatus.Success));
            return new CreatorActionService.CreateUsbResult(
                true,
                result.DataVolumeRoot ?? displayPath,
                new CreatorTransaction(CreatorStep.Complete),
                HostCachedSystemImagePath: systemImagePath,
                UsbSystemImagePath: result.SystemImagePath,
                DataImagePath: result.DataImagePath,
                SystemImageSha256: result.VerifiedSystemImageSha256,
                RestoredStorageSha256: result.RestoredStorageSha256);
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return Failure("Administrator confirmation was cancelled.", displayPath, "launcher.create.error.provisioning");
        }
        catch (Exception exception)
        {
            // This covers everything from starting the provisioner onwards, so the disk
            // may already have been touched. Unknown is the honest answer.
            RecordDiagnostic(journalPath, $"launcher: {exception.GetType().FullName}: {exception.Message}");
            return Failure(
                exception.Message,
                displayPath,
                "launcher.create.error.provisioning",
                "launcher.create.error.safety.unknown") with { JournalPath = journalPath };
        }
        finally
        {
            s_activeCancelPath = null;
            try
            {
                if (Directory.Exists(tempDirectory))
                {
                    Directory.Delete(tempDirectory, true);
                }
            }
            catch
            {
                // A later cleanup pass may remove the non-secret request file.
            }
        }

        CreatorActionService.CreateUsbResult Failure(
            string message,
            string path,
            string errorMessageKey = "launcher.create.error.provisioning",
            string errorSafetyMessageKey = "launcher.create.error.safety.unchanged") => new(
            false,
            path,
            transaction,
            message,
            CreatorStep.PrepareRelease,
            errorMessageKey,
            new Dictionary<string, string> { ["error"] = message },
            ErrorSafetyMessageKey: errorSafetyMessageKey,
            // "Unchanged" is said here only for failures before the provisioner was started,
            // or when Windows reported that its prompt was declined.
            UsbProvenUnchanged: errorSafetyMessageKey == "launcher.create.error.safety.unchanged");
    }

    /// <summary>The kept Secure Storage does not fit on the drive beside the new image; nothing was written.</summary>
    internal const string StorageDoesNotFitKey = "launcher.update.error.storage_does_not_fit";

    /// <summary>The copy of Secure Storage on the PC was refused before anything was written.</summary>
    internal const string StorageBackupInvalidKey = "launcher.update.error.backup_invalid";

    /// <summary>The stick was rewritten but Secure Storage on it is not the saved one; the copy on the PC is kept.</summary>
    internal const string StorageRestoreFailedKey = "launcher.update.error.restore_failed";

    private static volatile string? s_activeCancelPath;
    private static volatile bool s_cancelRequested;

    /// <summary>
    /// Asks the running provisioner to stop; false when no creation is running.
    /// </summary>
    /// <remarks>
    /// The provisioner runs elevated, so the unelevated launcher cannot signal it; it
    /// watches for this file instead and stops at its next cancellation point, releasing
    /// the volume locks, and the stick is left to be created again.
    /// </remarks>
    internal static bool RequestCancel()
    {
        var path = s_activeCancelPath;
        if (path is null) return false;
        try
        {
            File.WriteAllText(path, string.Empty);
            s_cancelRequested = true;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A failure that followed the operator's own request to stop, said as such.</summary>
    internal static CreatorActionService.CreateUsbResult AsCancelled(CreatorActionService.CreateUsbResult failure) => failure with
    {
        ErrorMessageKey = "launcher.create.error.cancelled",
        // Stopped before anything was written, the stick is as it was; otherwise it holds
        // part of an image and has to be created again.
        ErrorSafetyMessageKey = failure.ErrorSafetyMessageKey == "launcher.create.error.safety.unchanged"
            ? failure.ErrorSafetyMessageKey
            : "launcher.create.error.safety.possibly_modified"
    };

    /// <summary>Where USB creation journals are kept for this user.</summary>
    internal static string JournalDirectory => DexTorStorage.Journal;

    /// <summary>
    /// Adds the provisioner's own account of a failure to the journal, so the details
    /// survive even when the elevated process could not write there itself.
    /// </summary>
    internal static void RecordDiagnostic(string journalPath, string? diagnostic)
    {
        if (string.IsNullOrWhiteSpace(diagnostic)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
            File.AppendAllText(journalPath, $"{DateTimeOffset.UtcNow:O} result: {diagnostic.ReplaceLineEndings(" ")}{Environment.NewLine}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The message on screen still carries the failure.
        }
    }

    internal static string ResolveSystemImagePath(CreatorActionService.ReleaseConfig release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return File.Exists(release.Source) ? release.Source : release.DestinationPath;
    }

    internal static CreatorActionService.CreateUsbResult BuildProvisioningFailure(
        UsbProvisioningResult? result,
        string displayPath,
        CreatorTransaction transaction)
    {
        // "Nothing was written" is only said where the provisioner established it. A
        // result that could not be read at all establishes nothing.
        var provenUnchanged = ProvenUnchanged(result);
        var safetyKey = provenUnchanged
            ? "launcher.create.error.safety.unchanged"
            : result?.Status == UsbProvisioningStatus.InterruptedAfterDiskChange
                ? "launcher.create.error.safety.possibly_modified"
                : "launcher.create.error.safety.unknown";
        var message = result?.Message ?? "DexTor Provisioner failed.";

        var errorKey = ErrorMessageKeyFor(result?.Failure);
        var arguments = new Dictionary<string, string> { ["error"] = message };
        if (result?.Failure == UsbProvisioningFailure.DeviceFaulty && result.FailureOffsetBytes is { } offset)
        {
            // Where the stick stopped: the same place on a second attempt is the clearest
            // sign of a faulty stick or a fake capacity.
            errorKey = "launcher.create.error.device.faulty_at";
            arguments["at"] = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.0} GB", offset / (1024d * 1024d * 1024d));
        }

        return new CreatorActionService.CreateUsbResult(
            false,
            displayPath,
            transaction,
            message,
            CreatorStep.FormatUsb,
            errorKey,
            arguments,
            ErrorSafetyMessageKey: safetyKey,
            // Reported only once the stick was marked ready after a verified restore, so it
            // can come with a failure of a later step.
            RestoredStorageSha256: result?.RestoredStorageSha256,
            UsbProvenUnchanged: provenUnchanged);
    }

    /// <summary>
    /// Whether a provisioner's result is positive evidence that the drive was not changed - the
    /// one thing that lets a saved storage be dropped after a failure.
    /// </summary>
    /// <remarks>
    /// Only the provisioner's own statement counts, and only on a result that did not complete
    /// and did not pass the first disk change. A status alone is not evidence: "rejected" is
    /// also what an exception escaping the provisioner after the disk changed is reported as.
    /// </remarks>
    internal static bool ProvenUnchanged(UsbProvisioningResult? result) =>
        result is { DiskUnchanged: true, Status: UsbProvisioningStatus.Rejected or UsbProvisioningStatus.FailedBeforeDiskChange };

    /// <summary>
    /// The message shown for a failure, chosen by what kind of fault it was.
    /// </summary>
    /// <remarks>
    /// Each kind gets its own sentence because each one has a different next step: an
    /// image is downloaded again, a vanished stick is moved to another port, a
    /// write-protected one has a switch, a busy one needs something closed. A single
    /// "USB preparation error" with the raw Windows text behind it gave the operator
    /// none of that.
    /// </remarks>
    internal static string ErrorMessageKeyFor(UsbProvisioningFailure? failure) => failure switch
    {
        UsbProvisioningFailure.LiveImageBootAssets => "launcher.create.error.image",
        // Not the image the release key signed: the same advice - download it again.
        UsbProvisioningFailure.ImageNotAuthentic => "launcher.create.error.image",
        UsbProvisioningFailure.DeviceDisappeared => "launcher.create.error.device.disappeared",
        UsbProvisioningFailure.DeviceReplaced => "launcher.create.error.device.replaced",
        UsbProvisioningFailure.DeviceNotReady => "launcher.create.error.device.not_ready",
        UsbProvisioningFailure.DeviceWriteProtected => "launcher.create.error.device.write_protected",
        UsbProvisioningFailure.DeviceBusy => "launcher.create.error.device.busy",
        UsbProvisioningFailure.DeviceFaulty => "launcher.create.error.device.faulty",
        UsbProvisioningFailure.StorageDoesNotFit => StorageDoesNotFitKey,
        UsbProvisioningFailure.StorageBackupInvalid => StorageBackupInvalidKey,
        UsbProvisioningFailure.StorageRestoreFailed => StorageRestoreFailedKey,
        _ => "launcher.create.error.provisioning"
    };

    /// <summary>
    /// What can be said about the device after the provisioner vanished without a result.
    /// </summary>
    internal static string SafetyKeyForLostOutcome(UsbProvisioningStage? reachedStage) =>
        reachedStage is null or UsbProvisioningStage.Validating
            ? "launcher.create.error.safety.unknown"
            : "launcher.create.error.safety.possibly_modified";

    /// <summary>The elevated start of the provisioner.</summary>
    /// <remarks>
    /// Everything the provisioner may rely on is in these arguments, which cannot change once
    /// the Windows prompt is shown: the hash the request file must have, and the name of the
    /// pipe it reports to. It is given no path to write to.
    /// </remarks>
    internal static ProcessStartInfo BuildStartInfo(
        string requestPath,
        string requestSha256,
        string pipeName,
        string? launcherExecutable = null,
        string? cancelPath = null)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "DexTor.Provisioner.exe");
        var assembly = Path.Combine(AppContext.BaseDirectory, "DexTor.Provisioner.dll");
        var cancelArgument = string.IsNullOrWhiteSpace(cancelPath) ? string.Empty : $" --cancel \"{cancelPath}\"";
        var arguments = $"--request \"{requestPath}\" --request-sha256 {requestSha256} --pipe {pipeName}{cancelArgument} --execute";
        // The launcher carries the provisioner inside itself, so the elevated process is the
        // same portable file: nothing is unpacked beside it, and the Windows prompt names
        // the program the operator actually started.
        launcherExecutable ??= ResolveRunningLauncher();
        if (!string.IsNullOrWhiteSpace(launcherExecutable))
        {
            return new ProcessStartInfo(launcherExecutable)
            {
                Arguments = $"{DexTor.Provisioner.ProvisionerCommand.ModeArgument} {arguments}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
        }

        return File.Exists(executable)
            ? new ProcessStartInfo(executable)
            {
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            }
            : new ProcessStartInfo(ResolveDotnetHost())
            {
                Arguments = $"\"{assembly}\" {arguments}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
    }

    /// <summary>
    /// The <c>dotnet.exe</c> this process's shared runtime belongs to, for a development
    /// run that has no provisioner executable.
    /// </summary>
    /// <remarks>
    /// Never the bare name: it would be started elevated, and a bare name is looked for
    /// beside the program and along PATH. The shared runtime lives in
    /// <c>&lt;dotnet&gt;\shared\Microsoft.NETCore.App\&lt;version&gt;</c>; a self-contained
    /// build has no such host and never gets here, because it carries the provisioner.
    /// </remarks>
    internal static string ResolveDotnetHost(string? runtimeDirectory = null)
    {
        runtimeDirectory ??= System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var host = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", "..", "dotnet.exe"));
        return File.Exists(host)
            ? host
            : throw new FileNotFoundException("DexTor Provisioner executable was not found.", host);
    }

    /// <summary>The launcher executable of this process, or null when hosted elsewhere (tests).</summary>
    private static string? ResolveRunningLauncher()
    {
        var entry = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        var path = Environment.ProcessPath;
        return string.Equals(entry, "DexTor.Launcher", StringComparison.Ordinal) && File.Exists(path) ? path : null;
    }

    /// <summary>What the provisioner said before it ended.</summary>
    internal sealed record ProvisioningOutcome(UsbProvisioningStage? ReachedStage, UsbProvisioningResult? Result);

    /// <summary>How long after the provisioner has exited its last lines are still waited for.</summary>
    private static readonly TimeSpan PipeDrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Follows the provisioner over its pipe until it exits: passes progress on, keeps the
    /// journal, and returns the result it sent and the furthest stage it reported.
    /// </summary>
    private static async Task<ProvisioningOutcome> MonitorAsync(
        Process process,
        ProvisionerPipeServer pipe,
        Guid requestId,
        string journalPath,
        IProgress<CreatorActionService.CreatorStepProgress> progress)
    {
        var receiver = new EventReceiver(requestId, journalPath, progress);
        using var stop = new CancellationTokenSource();
        var reading = pipe.ReadEventsAsync(receiver.Receive, stop.Token);
        await process.WaitForExitAsync();
        // The provisioner closes its end as it exits, which ends the reading once everything
        // it sent has been read. If it never connected there is nothing to wait for.
        await Task.WhenAny(reading, Task.Delay(PipeDrainTimeout));
        stop.Cancel();
        try
        {
            await reading;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Nobody connected, or the connection broke: what was received stands.
        }

        return new ProvisioningOutcome(receiver.Cursor.Stage, receiver.Result);
    }

    /// <summary>
    /// Takes the provisioner's events: progress to the wizard, journal lines to the journal,
    /// the result to the caller.
    /// </summary>
    internal sealed class EventReceiver(
        Guid requestId,
        string journalPath,
        IProgress<CreatorActionService.CreatorStepProgress> progress)
    {
        /// <summary>A run's journal is a few kilobytes; this stops a runaway sender, not a real one.</summary>
        internal const long MaxJournalBytes = 8L * 1024 * 1024;

        private long _journalBytes;

        internal ProgressCursor Cursor { get; } = new();

        internal UsbProvisioningResult? Result { get; private set; }

        internal void Receive(UsbProvisioningEvent message)
        {
            if (message.Result is { } result)
            {
                // A request that could not even be read is rejected under an empty id.
                if (result.RequestId == requestId || result.RequestId == Guid.Empty) Result = result;
                return;
            }

            if (message.RequestId != requestId) return;
            if (message.Progress is { } update)
            {
                ReportProgress(update, requestId, Cursor, progress);
            }
            else if (message.Journal is { } entry && _journalBytes < MaxJournalBytes)
            {
                _journalBytes += WriteJournal(journalPath, requestId, entry);
            }
        }
    }

    /// <summary>
    /// Writes one journal entry the provisioner reported: every entry to the <c>.log</c>, and
    /// a step also to the <c>.json</c> that holds the last state. Returns the bytes written.
    /// </summary>
    /// <remarks>
    /// Written here, by the launcher with the user's own rights, in the user's own folder -
    /// where the person at the screen will look, whoever the elevated process ran as.
    /// </remarks>
    internal static long WriteJournal(string journalPath, Guid requestId, UsbProvisioningJournalEntry entry)
    {
        const int maxEntryLength = 64 * 1024;
        try
        {
            var directory = Path.GetDirectoryName(journalPath)!;
            Directory.CreateDirectory(directory);
            var text = (entry.Text ?? string.Empty).ReplaceLineEndings(" ");
            if (text.Length > maxEntryLength) text = text[..maxEntryLength];
            if (!string.IsNullOrWhiteSpace(entry.State))
            {
                var detail = entry.Detail is { Length: > maxEntryLength } ? entry.Detail[..maxEntryLength] : entry.Detail;
                File.WriteAllText(
                    Path.ChangeExtension(journalPath, ".json"),
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        RequestId = requestId,
                        state = entry.State,
                        diagnosticDetail = detail,
                        updatedUtc = entry.Utc
                    }));
            }

            var line = $"{entry.Utc:O} {text}{Environment.NewLine}";
            File.AppendAllText(journalPath, line);
            return line.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Diagnostics only; the result still reports the authoritative failure.
            return 0;
        }
    }


    /// <summary>What was last passed on from the provisioner's progress reports.</summary>
    internal sealed class ProgressCursor
    {
        internal UsbProvisioningStage? Stage { get; set; }
        internal DateTimeOffset Updated { get; set; }
    }

    internal static void ReportProgress(
        UsbProvisioningProgress? update,
        Guid requestId,
        ProgressCursor cursor,
        IProgress<CreatorActionService.CreatorStepProgress> progress)
    {
        if (update is null || update.RequestId != requestId) return;
        // A new stage is always passed on; within a stage, only fresh byte counts are.
        if (update.Stage == cursor.Stage && (update.BytesTotal <= 0 || update.UpdatedUtc == cursor.Updated)) return;
        cursor.Stage = update.Stage;
        cursor.Updated = update.UpdatedUtc;
        progress.Report(new CreatorActionService.CreatorStepProgress(
            MapStage(update.Stage),
            update.Stage == UsbProvisioningStage.Complete
                ? CreatorActionService.CreatorStepStatus.Success
                : CreatorActionService.CreatorStepStatus.Info,
            StageMessageKey(update.Stage),
            BytesDone: update.BytesDone,
            BytesTotal: update.BytesTotal));
    }

    internal static CreatorStep MapStage(UsbProvisioningStage stage) => stage switch
    {
        UsbProvisioningStage.Validating => CreatorStep.ConfirmErase,
        UsbProvisioningStage.CleaningDisk
            or UsbProvisioningStage.FormattingDataVolume
            or UsbProvisioningStage.WaitingForDataVolume
            // Waiting for the device to come back belongs to the step that was running,
            // not to "finished", which is where the default would have put it.
            or UsbProvisioningStage.WaitingForDevice => CreatorStep.FormatUsb,
        UsbProvisioningStage.WritingSystemImage or UsbProvisioningStage.CopyingWindowsImage => CreatorStep.WriteSystemImage,
        UsbProvisioningStage.CreatingPrivateStorage or UsbProvisioningStage.RestoringPrivateStorage => CreatorStep.CreateDataImage,
        UsbProvisioningStage.Verifying => CreatorStep.VerifyUsb,
        _ => CreatorStep.Complete
    };

    internal static string StageMessageKey(UsbProvisioningStage stage) => stage == UsbProvisioningStage.RestoringPrivateStorage
        // With the other texts of the update, which is the only place this stage occurs.
        ? "launcher.update.provisioner_restoring"
        : $"launcher.wizard.create.provisioner_{stage.ToString().ToLowerInvariant()}";
}
