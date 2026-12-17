using System.Security.Cryptography;

using DexTor.Contracts;

namespace DexTor.Provisioner;

/// <summary>
/// The stick was rewritten, but Secure Storage on it is not the storage that was saved.
/// </summary>
/// <remarks>The stick is not marked ready and the copy on the PC stays where it is.</remarks>
public sealed class StorageRestoreException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>The storage that is being kept does not fit on the drive beside the new image.</summary>
public sealed class StorageDoesNotFitException()
    : InvalidOperationException("The selected USB has too little space for the new DexTor OS image and the Secure Storage that is being kept.");

/// <summary>A verified copy of Secure Storage, held open from the check to the restore.</summary>
internal sealed class RestorableStorage(StorageBackupManifest manifest, Stream blocks) : IDisposable
{
    internal StorageBackupManifest Manifest { get; } = manifest;

    /// <summary>
    /// The blocks file, opened once without write or delete sharing: the bytes written to the
    /// stick are read from the very handle whose content was verified before the erase.
    /// </summary>
    internal Stream Blocks { get; } = blocks;

    public void Dispose() => Blocks.Dispose();
}

/// <summary>
/// Puts a kept Secure Storage back into the new <c>data.img</c> of a rewritten stick.
/// </summary>
/// <remarks>
/// <para>
/// This runs in the elevated provisioner on files in the launcher user's folder, so nothing
/// about them is taken on trust. The manifest must lie directly in the launcher's backup
/// folder - the one beside the request this start is bound to - and hash to what the request
/// says; both files are opened as ordinary files without following a link
/// (<see cref="StorageBackupStore.OpenGuarded"/>); the manifest must be a verified one of
/// exactly the size <c>data.img</c> will get; and the image rebuilt from the copy must hash to
/// the manifest's SHA-256. All of that happens in <see cref="Open"/>, before the disk is touched.
/// </para>
/// <para>
/// After the stick is rewritten, <see cref="RestoreAndVerify"/> writes the stored blocks into
/// the existing <c>data.img</c> - opened, never created or resized - flushes it, and reads the
/// whole file back from the stick. Only the same SHA-256 lets the caller go on to mark the
/// stick ready.
/// </para>
/// </remarks>
internal static class StorageRestorer
{
    /// <summary>
    /// Null when the request keeps no storage. Otherwise the verified copy, or a
    /// <see cref="StorageBackupException"/> saying why it was refused.
    /// </summary>
    internal static RestorableStorage? Open(
        UsbProvisioningRequest request,
        string? backupRoot,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.StorageBackupManifestPath))
        {
            if (!string.IsNullOrWhiteSpace(request.StorageBackupManifestSha256))
            {
                throw Invalid("The request names a Secure Storage backup hash without a backup.");
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(backupRoot))
        {
            throw new StorageBackupException(
                StorageBackupFailure.InvalidLocation,
                "This start has no Secure Storage backup folder, so the backup was refused.");
        }

        var expectedManifestHash = request.StorageBackupManifestSha256?.Trim();
        if (expectedManifestHash is not { Length: 64 } || !expectedManifestHash.All(char.IsAsciiHexDigit))
        {
            throw Invalid("The request does not carry the Secure Storage backup manifest's SHA-256.");
        }

        var id = StorageBackupStore.RequireInsideRoot(backupRoot, request.StorageBackupManifestPath);
        StorageBackupManifest manifest;
        using (var manifestFile = StorageBackupStore.OpenGuarded(backupRoot, id, StorageBackupStore.ManifestFileName))
        {
            // Read once, hashed, and only then parsed - the same bytes.
            var bytes = StorageBackupStore.ReadManifestBytes(manifestFile);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedManifestHash, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid("The Secure Storage backup manifest changed after the update was confirmed.");
            }

            manifest = StorageBackupStore.ParseManifest(bytes);
        }

        if (manifest.State != StorageBackupStore.StateVerified)
        {
            throw Invalid("The Secure Storage backup was never verified.");
        }

        if (!string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("The Secure Storage backup manifest belongs to another backup.");
        }

        if (manifest.LogicalSizeBytes != request.DataImageSizeBytes)
        {
            throw Invalid("The Secure Storage backup does not have the size the new storage file is created with.");
        }

        // Past the Windows cache: the bytes checked and later written are read from the disk.
        var blocks = StorageBackupStore.OpenGuarded(backupRoot, id, StorageBackupStore.BlocksFileName, unbuffered: true);
        try
        {
            StorageBackupStore.RequireMatches(manifest, blocks, progress, cancellationToken);
            return new RestorableStorage(manifest, blocks);
        }
        catch
        {
            blocks.Dispose();
            throw;
        }

        static StorageBackupException Invalid(string message) => new(StorageBackupFailure.VerificationFailed, message);
    }

    /// <summary>
    /// Writes the copy into <c>DEXTOR\storage\data.img</c> below <paramref name="dataRoot"/>
    /// and returns the SHA-256 (lower-case hex) of the file as read back from the stick.
    /// </summary>
    /// <param name="readBack">Hashes a file from the device; replaced in tests.</param>
    /// <exception cref="StorageRestoreException">The file on the stick is not the saved storage.</exception>
    internal static string RestoreAndVerify(
        RestorableStorage backup,
        string dataRoot,
        Action<long, long>? progress = null,
        Func<string, Action<long, long>?, CancellationToken, string>? readBack = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var manifest = backup.Manifest;
        var dataImagePath = Path.Combine(Path.GetFullPath(dataRoot), "DEXTOR", "storage", "data.img");
        var total = manifest.StoredBytes + manifest.LogicalSizeBytes;
        try
        {
            // Opened, never created: the file made a moment ago, zeros at its full size, is
            // the one that is written into. A second FileMode.Create would cut it to nothing.
            using (var target = new FileStream(dataImagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough))
            {
                if (target.Length != manifest.LogicalSizeBytes)
                {
                    throw new StorageRestoreException("The new Secure Storage file does not have the size of the saved one.");
                }

                StorageBackupStore.Restore(
                    manifest,
                    backup.Blocks,
                    target,
                    progress is null ? null : (done, _) => progress(done, total),
                    cancellationToken);
                DurableFlush.Flush(target);
            }
        }
        catch (StorageBackupException exception)
        {
            throw new StorageRestoreException(exception.Message, exception);
        }

        if (new FileInfo(dataImagePath).Length != manifest.LogicalSizeBytes)
        {
            throw new StorageRestoreException("The Secure Storage file changed size while it was restored.");
        }

        // From the stick, not from the Windows cache the writes may still sit in.
        var actual = (readBack ?? UnbufferedFile.Sha256)(
            dataImagePath,
            progress is null ? null : (done, _) => progress(manifest.StoredBytes + done, total),
            cancellationToken);
        if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageRestoreException(
                "Secure Storage on the USB drive does not match the copy saved on this PC after it was written back.");
        }

        return manifest.Sha256.ToLowerInvariant();
    }

    /// <summary>
    /// Everything between "the payload is on the stick" and "the stick is ready", in the one
    /// order that is safe: the kept storage is written back and read back from the stick, then
    /// everything written is checked (<paramref name="verifyWritten"/>), and only then is the
    /// stick marked ready - with the copy it was restored from named in its metadata.
    /// </summary>
    /// <returns>
    /// The payload's verification, and the restored storage's SHA-256 - null when nothing was
    /// kept. Returning at all means the stick is marked ready; any failure throws before that.
    /// </returns>
    internal static async Task<(UsbPayloadVerificationResult Verification, string? RestoredStorageSha256)> RestoreVerifyAndMarkReadyAsync(
        UsbProvisioningRequest request,
        string dataRoot,
        RestorableStorage? kept,
        Func<Task<UsbPayloadVerificationResult>> verifyWritten,
        Action<UsbProvisioningStage>? enter = null,
        Action<long, long>? restoreProgress = null,
        Func<string, Action<long, long>?, CancellationToken, string>? readBack = null,
        CancellationToken cancellationToken = default)
    {
        string? restoredSha256 = null;
        if (kept is not null)
        {
            // Before anything can call the stick ready: its metadata still says "verifying",
            // so DexTor OS does not take the empty file for a new storage.
            enter?.Invoke(UsbProvisioningStage.RestoringPrivateStorage);
            restoredSha256 = RestoreAndVerify(kept, dataRoot, restoreProgress, readBack, cancellationToken);
        }

        var verification = await verifyWritten().ConfigureAwait(false);
        UsbPayloadVerifier.MarkReady(
            dataRoot,
            request.RequestId,
            verification,
            request.SystemImageVersion,
            request.SystemImageFileName,
            kept?.Manifest.Id,
            restoredSha256);
        return (verification, restoredSha256);
    }

    /// <summary>
    /// The launcher's backup folder for the request this start is bound to:
    /// <c>&lt;root&gt;\Provisioning\&lt;id&gt;\request.json</c> gives <c>&lt;root&gt;\storage-backup</c>.
    /// </summary>
    /// <remarks>
    /// Derived from the request's path, which is on the command line and so fixed when Windows
    /// showed its prompt - not from this process's own profile, which is another account's when
    /// an administrator approved the prompt for a standard user.
    /// </remarks>
    internal static string? BackupRootFor(string? requestPath)
    {
        if (string.IsNullOrWhiteSpace(requestPath) || !Path.IsPathFullyQualified(requestPath)) return null;
        var requestDirectory = Path.GetDirectoryName(Path.GetFullPath(requestPath));
        var provisioning = Path.GetDirectoryName(requestDirectory);
        var root = Path.GetDirectoryName(provisioning);
        if (string.IsNullOrEmpty(root)
            || !Guid.TryParseExact(Path.GetFileName(requestDirectory), "N", out _)
            || !string.Equals(Path.GetFileName(provisioning), "Provisioning", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return DexTorStorage.StorageBackupUnder(root);
    }
}
