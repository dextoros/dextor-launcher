using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DexTor.Contracts;

/// <summary>A run of stored bytes: <see cref="Length"/> bytes of the image starting at <see cref="Offset"/>.</summary>
public sealed record StorageBackupExtent(long Offset, long Length);

/// <summary>The stick the storage was read from.</summary>
public sealed record StorageBackupDevice(string UniqueId, string SerialNumber, long CapacityBytes);

/// <summary>A DexTor OS image as the launcher knew it: file name, version from that name, SHA-256.</summary>
public sealed record StorageBackupImage(string? FileName, string? Version, string? Sha256);

/// <summary>
/// What the stick's own metadata said when the copy was made: the id of the provisioning run
/// that created the stick and when it was verified. Every rewrite of a stick gives it a new
/// request id, so a ready stick that still carries this one was never erased since the copy
/// was made - its storage is the same or newer, and the copy is redundant.
/// </summary>
public sealed record StorageBackupSource(string? RequestId, string? VerifiedUtc);

/// <summary>
/// Describes one copy of a stick's Secure Storage (<c>DEXTOR\storage\data.img</c>) kept on the PC
/// while the stick is rewritten with a newer DexTor OS.
/// </summary>
/// <param name="State">
/// <see cref="StorageBackupStore.StateCopying"/> while the copy is being made (the stick is
/// untouched), <see cref="StorageBackupStore.StateVerified"/> once the copy has been read back
/// and hashes to <see cref="Sha256"/> - only then may the stick be erased - and
/// <see cref="StorageBackupStore.StateRestored"/> once the provisioner reported the storage back
/// on the stick with that same hash.
/// </param>
/// <param name="LogicalSizeBytes">The size of <c>data.img</c>; the restored file has exactly this size.</param>
/// <param name="BlockSizeBytes">The unit the image was read in; a block of zeros is not stored.</param>
/// <param name="StoredBytes">The length of the blocks file: the sum of all extents.</param>
/// <param name="Sha256">SHA-256 of the whole image, zeros included, as read from the stick. Lower-case hex.</param>
/// <param name="Extents">Where the stored bytes belong, in the order they lie in the blocks file.</param>
public sealed record StorageBackupManifest(
    int Schema,
    string Id,
    string State,
    long LogicalSizeBytes,
    int BlockSizeBytes,
    long StoredBytes,
    string Sha256,
    IReadOnlyList<StorageBackupExtent> Extents,
    StorageBackupDevice Device,
    StorageBackupImage? NewImage,
    StorageBackupImage? PreviousImage,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? VerifiedUtc = null,
    DateTimeOffset? RestoredUtc = null,
    StorageBackupSource? Source = null);

public enum StorageBackupFailure
{
    /// <summary>Reading, writing or parsing failed.</summary>
    Io,

    /// <summary>The PC's disk has too little room for the copy. The stick is untouched.</summary>
    InsufficientSpace,

    /// <summary>The copy does not hash to what was read from the stick, or the manifest is not a valid one.</summary>
    VerificationFailed,

    /// <summary>The manifest or its files are not where a backup of this launcher can be.</summary>
    InvalidLocation
}

public sealed class StorageBackupException(StorageBackupFailure failure, string message, Exception? inner = null)
    : IOException(message, inner)
{
    public StorageBackupFailure Failure { get; } = failure;
}

/// <summary>What <see cref="StorageBackupStore.Create"/> made.</summary>
/// <param name="Skipped">
/// True when the image was zeros from end to end - the guest never created a storage in it -
/// so there is nothing to keep and no backup folder was left.
/// </param>
/// <param name="ManifestSha256">
/// SHA-256 of the verified manifest's bytes exactly as they were written - what the provisioner
/// is told to expect, so that it is the manifest verified here and not whatever is at that path later.
/// </param>
public sealed record StorageBackupResult(bool Skipped, long LogicalSizeBytes, string? ManifestPath, StorageBackupManifest? Manifest, string? ManifestSha256 = null);

public sealed class StorageBackupOptions
{
    public int BlockSizeBytes { get; init; } = StorageBackupStore.DefaultBlockSizeBytes;

    /// <summary>Free bytes on the volume holding a path; replaced in tests.</summary>
    public Func<string, long>? FreeSpace { get; init; }

    /// <summary>Kept free on the PC's disk at all times while copying.</summary>
    public long MinimumFreeBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Called with the backup folder after the copy is on disk and before it is read back; tests only.</summary>
    public Action<string>? BeforeVerify { get; init; }

    /// <summary>What the stick's metadata said when the copy was made; recorded in the manifest.</summary>
    public StorageBackupSource? Stick { get; init; }
}

/// <summary>
/// Writes, checks and restores the copy of Secure Storage that an OS update keeps on the PC.
/// </summary>
/// <remarks>
/// <para>
/// The copy is sparse-aware by content: the image is read in fixed blocks and a block of zeros is
/// not stored (the launcher creates <c>data.img</c> as zeros and the guest's LUKS volume fills only
/// part of it). The manifest lists where the stored blocks belong and carries the SHA-256 of the
/// whole image, zeros included, as it was read from the stick.
/// </para>
/// <para>
/// Two rules are enforced here rather than left to callers. A manifest becomes "verified" only
/// after the copy was flushed, opened again and the image rebuilt from it hashed to the SHA-256
/// read from the stick. And nothing here ever deletes a verified copy on its own: only
/// <see cref="Delete"/>, called by the launcher after the provisioner confirmed the restore.
/// </para>
/// </remarks>
public static partial class StorageBackupStore
{
    public const int CurrentSchema = 1;
    public const string ManifestFileName = "manifest.json";
    public const string BlocksFileName = "blocks.bin";
    public const string StateCopying = "copying";
    public const string StateVerified = "verified";
    public const string StateRestored = "restored";
    public const int DefaultBlockSizeBytes = 1024 * 1024;

    /// <summary>A manifest larger than this is not one this launcher wrote.</summary>
    public const int MaxManifestBytes = 32 * 1024 * 1024;

    private const int MinBlockSizeBytes = 512;
    private const int MaxBlockSizeBytes = 64 * 1024 * 1024;
    private const int FreeSpaceCheckEveryBlocks = 16;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    /// <summary>A backup's folder name: 32 hex digits, nothing that could be a path.</summary>
    public static bool IsValidId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);

    /// <summary>
    /// Copies the image in <paramref name="source"/> into a new folder below <paramref name="backupRoot"/>
    /// and verifies the copy. Returns only a verified backup, or "skipped" for an image of zeros.
    /// </summary>
    /// <remarks>
    /// The caller holds <paramref name="source"/> open exclusively, so the image cannot change
    /// while it is read. On any failure the unfinished folder is removed and the source was
    /// only ever read.
    /// </remarks>
    public static StorageBackupResult Create(
        Stream source,
        string backupRoot,
        StorageBackupDevice device,
        StorageBackupImage? newImage = null,
        StorageBackupImage? previousImage = null,
        StorageBackupOptions? options = null,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupRoot);
        options ??= new StorageBackupOptions();
        var blockSize = options.BlockSizeBytes;
        if (blockSize is < MinBlockSizeBytes or > MaxBlockSizeBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The backup block size is out of range.");
        }

        var logicalSize = source.Length;
        if (logicalSize <= 0)
        {
            throw new StorageBackupException(StorageBackupFailure.Io, "The Secure Storage image is empty.");
        }

        var freeSpace = options.FreeSpace ?? DefaultFreeSpace;
        var id = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetFullPath(backupRoot), id);
        var manifestPath = Path.Combine(directory, ManifestFileName);
        var blocksPath = Path.Combine(directory, BlocksFileName);
        var keep = false;
        try
        {
            Directory.CreateDirectory(directory);
            RequireFreeSpace(freeSpace, directory, options.MinimumFreeBytes + blockSize);
            var manifest = new StorageBackupManifest(
                CurrentSchema, id, StateCopying, logicalSize, blockSize, 0, string.Empty, [],
                device, newImage, previousImage, DateTimeOffset.UtcNow, Source: options.Stick);
            WriteManifest(manifestPath, manifest);

            var extents = new List<StorageBackupExtent>();
            long stored = 0;
            byte[] sourceHash;
            using (var blocks = new FileStream(blocksPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[blockSize];
                source.Position = 0;
                long offset = 0;
                long blockIndex = 0;
                progress?.Invoke(0, logicalSize);
                while (offset < logicalSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(blockSize, logicalSize - offset);
                    var block = buffer.AsSpan(0, count);
                    try
                    {
                        source.ReadExactly(block);
                    }
                    catch (EndOfStreamException exception)
                    {
                        throw new StorageBackupException(StorageBackupFailure.Io, "The Secure Storage image ended early while it was read.", exception);
                    }

                    hash.AppendData(block);
                    if (block.IndexOfAnyExcept((byte)0) >= 0)
                    {
                        if (blockIndex % FreeSpaceCheckEveryBlocks == 0)
                        {
                            RequireFreeSpace(freeSpace, directory, options.MinimumFreeBytes + (long)blockSize * FreeSpaceCheckEveryBlocks);
                        }

                        try
                        {
                            blocks.Write(block);
                        }
                        catch (IOException exception) when (IsDiskFull(exception))
                        {
                            throw NoSpace(exception);
                        }

                        if (extents.Count > 0 && extents[^1].Offset + extents[^1].Length == offset)
                        {
                            extents[^1] = extents[^1] with { Length = extents[^1].Length + count };
                        }
                        else
                        {
                            extents.Add(new StorageBackupExtent(offset, count));
                        }

                        stored += count;
                        blockIndex++;
                    }

                    offset += count;
                    progress?.Invoke(offset, logicalSize);
                }

                if (source.Length != logicalSize)
                {
                    throw new StorageBackupException(StorageBackupFailure.Io, "The Secure Storage image changed size while it was read.");
                }

                sourceHash = hash.GetHashAndReset();
                try
                {
                    blocks.Flush(flushToDisk: true);
                }
                catch (IOException exception) when (IsDiskFull(exception))
                {
                    throw NoSpace(exception);
                }
            }

            if (stored == 0)
            {
                // Zeros from end to end: the guest never made a storage. Nothing to keep.
                return new StorageBackupResult(true, logicalSize, null, null);
            }

            manifest = manifest with
            {
                StoredBytes = stored,
                Sha256 = Convert.ToHexStringLower(sourceHash),
                Extents = extents
            };
            WriteManifest(manifestPath, manifest);
            options.BeforeVerify?.Invoke(directory);

            // Read back from the files just closed - not from what this method still holds in
            // memory - and only a copy that rebuilds the very image read from the stick counts.
            var reread = ReadManifest(manifestPath);
            if (reread.State != StateCopying || !ManifestsDescribeSameCopy(reread, manifest))
            {
                throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage copy's manifest changed while it was being written.");
            }

            // Past the Windows cache where the volume allows it: what is hashed here is what
            // the disk holds, not what is still waiting in memory to be written.
            using (var blocks = OpenForVerification(blocksPath))
            {
                RequireMatches(reread, blocks, null, cancellationToken);
            }

            // Written through and flushed, the rename and the folder too: once this returns
            // the erase may start, and a power loss must not find a "copying" manifest.
            var verified = reread with { State = StateVerified, VerifiedUtc = DateTimeOffset.UtcNow };
            var manifestSha256 = WriteManifest(manifestPath, verified);
            keep = true;
            return new StorageBackupResult(false, logicalSize, manifestPath, verified, manifestSha256);
        }
        catch (IOException exception) when (exception is not StorageBackupException)
        {
            throw IsDiskFull(exception)
                ? NoSpace(exception)
                : new StorageBackupException(StorageBackupFailure.Io, $"Secure Storage could not be copied to this PC: {exception.Message}", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new StorageBackupException(StorageBackupFailure.Io, $"Secure Storage could not be copied to this PC: {exception.Message}", exception);
        }
        finally
        {
            if (!keep)
            {
                // Never a verified copy: the manifest is marked verified as the last step above.
                TryDeleteDirectory(directory);
            }
        }
    }

    /// <summary>Reads a manifest and checks that it is a well-formed one. Says nothing about the blocks file.</summary>
    public static StorageBackupManifest ReadManifest(string manifestPath)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            bytes = ReadManifestBytes(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && exception is not StorageBackupException)
        {
            throw new StorageBackupException(StorageBackupFailure.Io, $"The Secure Storage backup manifest cannot be read: {exception.Message}", exception);
        }

        return ParseManifest(bytes);
    }

    /// <summary>The bytes of an open manifest file, refused when it is not of a manifest's size.</summary>
    public static byte[] ReadManifestBytes(Stream stream)
    {
        if (stream.Length is 0 or > MaxManifestBytes)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage backup manifest has an unexpected size.");
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Parses manifest bytes and checks every field the restore relies on.</summary>
    public static StorageBackupManifest ParseManifest(ReadOnlySpan<byte> bytes)
    {
        StorageBackupManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<StorageBackupManifest>(bytes, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage backup manifest is not valid.", exception);
        }

        var defect = manifest is null ? "it is empty" : DescribeDefect(manifest);
        if (manifest is null || defect is not null)
        {
            throw new StorageBackupException(
                StorageBackupFailure.VerificationFailed,
                $"The Secure Storage backup manifest is not valid: {defect}.");
        }

        return manifest;
    }

    /// <summary>What is wrong with a manifest's fields, or null when they are consistent.</summary>
    internal static string? DescribeDefect(StorageBackupManifest manifest)
    {
        if (manifest.Schema != CurrentSchema) return "unknown schema";
        if (!IsValidId(manifest.Id)) return "invalid id";
        if (manifest.State is not (StateCopying or StateVerified or StateRestored)) return "unknown state";
        if (manifest.BlockSizeBytes is < MinBlockSizeBytes or > MaxBlockSizeBytes) return "block size out of range";
        if (manifest.LogicalSizeBytes <= 0) return "no image size";
        if (manifest.Device is null) return "no device";
        if (manifest.Extents is null) return "no extents";
        if (manifest.State == StateCopying) return null;
        if (manifest.Sha256 is not { Length: 64 } || !manifest.Sha256.All(char.IsAsciiHexDigit)) return "invalid SHA-256";
        long end = 0;
        long sum = 0;
        foreach (var extent in manifest.Extents)
        {
            if (extent is null || extent.Length <= 0 || extent.Offset < end) return "extents overlap or are out of order";
            if (extent.Offset % manifest.BlockSizeBytes != 0) return "an extent does not start on a block";
            if (extent.Offset > manifest.LogicalSizeBytes - extent.Length) return "an extent lies beyond the image";
            end = extent.Offset + extent.Length;
            if (end != manifest.LogicalSizeBytes && extent.Length % manifest.BlockSizeBytes != 0) return "an extent does not end on a block";
            sum = checked(sum + extent.Length);
        }

        if (sum != manifest.StoredBytes) return "the stored size does not match the extents";
        return sum == 0 ? "nothing is stored" : null;
    }

    /// <summary>
    /// Rebuilds the image from <paramref name="blocks"/> and returns its SHA-256 (lower-case hex),
    /// with zeros wherever the manifest stores nothing.
    /// </summary>
    public static string ComputeLogicalSha256(
        StorageBackupManifest manifest,
        Stream blocks,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(blocks);
        if (blocks.Length != manifest.StoredBytes)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage copy has an unexpected size.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[manifest.BlockSizeBytes];
        var zeros = new byte[manifest.BlockSizeBytes];
        long position = 0;
        blocks.Position = 0;
        progress?.Invoke(0, manifest.LogicalSizeBytes);

        void AppendZeros(long until)
        {
            while (position < until)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(zeros.Length, until - position);
                hash.AppendData(zeros, 0, count);
                position += count;
                progress?.Invoke(position, manifest.LogicalSizeBytes);
            }
        }

        foreach (var extent in manifest.Extents)
        {
            AppendZeros(extent.Offset);
            var remaining = extent.Length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, remaining);
                ReadBlocks(blocks, buffer.AsSpan(0, count));
                hash.AppendData(buffer, 0, count);
                remaining -= count;
                position += count;
                progress?.Invoke(position, manifest.LogicalSizeBytes);
            }
        }

        AppendZeros(manifest.LogicalSizeBytes);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Throws unless the image rebuilt from <paramref name="blocks"/> hashes to the manifest's SHA-256.</summary>
    public static void RequireMatches(
        StorageBackupManifest manifest,
        Stream blocks,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var actual = ComputeLogicalSha256(manifest, blocks, progress, cancellationToken);
        if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage copy on this PC does not match what was read from the USB drive.");
        }
    }

    /// <summary>
    /// Reads the manifest and blocks of the backup in <paramref name="backupDirectory"/> and
    /// returns the manifest only if it is verified and the blocks still rebuild the image.
    /// </summary>
    public static StorageBackupManifest VerifyBackup(string backupDirectory, Action<long, long>? progress = null, CancellationToken cancellationToken = default) =>
        VerifyBackup(backupDirectory, out _, progress, cancellationToken);

    /// <summary>
    /// The same, also giving the SHA-256 of the manifest bytes that were read and verified -
    /// the value to bind a provisioning request to.
    /// </summary>
    public static StorageBackupManifest VerifyBackup(string backupDirectory, out string manifestSha256, Action<long, long>? progress = null, CancellationToken cancellationToken = default)
    {
        byte[] manifestBytes;
        try
        {
            using var manifestFile = new FileStream(Path.Combine(backupDirectory, ManifestFileName), FileMode.Open, FileAccess.Read, FileShare.Read);
            manifestBytes = ReadManifestBytes(manifestFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && exception is not StorageBackupException)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, $"The Secure Storage backup manifest cannot be read: {exception.Message}", exception);
        }

        manifestSha256 = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        var manifest = ParseManifest(manifestBytes);
        if (manifest.State != StateVerified)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage copy on this PC was never completed.");
        }

        try
        {
            using var blocks = OpenForVerification(Path.Combine(backupDirectory, BlocksFileName));
            RequireMatches(manifest, blocks, progress, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && exception is not StorageBackupException)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, $"The Secure Storage copy on this PC cannot be read: {exception.Message}", exception);
        }

        return manifest;
    }

    /// <summary>
    /// Writes the stored blocks into <paramref name="target"/> at their offsets. The target is an
    /// existing image of exactly the manifest's size, reading as zeros; it is never resized.
    /// </summary>
    public static void Restore(
        StorageBackupManifest manifest,
        Stream blocks,
        Stream target,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(target);
        if (target.Length != manifest.LogicalSizeBytes)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The new Secure Storage image does not have the size of the saved one.");
        }

        if (blocks.Length != manifest.StoredBytes)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage copy has an unexpected size.");
        }

        var buffer = new byte[manifest.BlockSizeBytes];
        long done = 0;
        blocks.Position = 0;
        progress?.Invoke(0, manifest.StoredBytes);
        foreach (var extent in manifest.Extents)
        {
            target.Position = extent.Offset;
            var remaining = extent.Length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, remaining);
                ReadBlocks(blocks, buffer.AsSpan(0, count));
                target.Write(buffer, 0, count);
                remaining -= count;
                done += count;
                progress?.Invoke(done, manifest.StoredBytes);
            }
        }

        target.Flush();
        if (target.Length != manifest.LogicalSizeBytes)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage image changed size while it was restored.");
        }
    }

    /// <summary>Rewrites the manifest with a new state, atomically.</summary>
    public static StorageBackupManifest MarkState(string manifestPath, string state)
    {
        var manifest = ReadManifest(manifestPath);
        var updated = manifest with
        {
            State = state,
            RestoredUtc = state == StateRestored ? DateTimeOffset.UtcNow : manifest.RestoredUtc
        };
        WriteManifest(manifestPath, updated);
        return updated;
    }

    /// <summary>
    /// The backups below <paramref name="backupRoot"/> that hold a storage not yet back on a stick:
    /// verified and not restored. Oldest first.
    /// </summary>
    public static IReadOnlyList<(string ManifestPath, StorageBackupManifest Manifest)> FindPending(string backupRoot)
    {
        var found = new List<(string, StorageBackupManifest)>();
        foreach (var directory in SafeDirectories(backupRoot))
        {
            if (!IsValidId(Path.GetFileName(directory))) continue;
            var manifestPath = Path.Combine(directory, ManifestFileName);
            try
            {
                if (!File.Exists(manifestPath)) continue;
                var manifest = ReadManifest(manifestPath);
                if (manifest.State == StateVerified
                    && string.Equals(manifest.Id, Path.GetFileName(directory), StringComparison.OrdinalIgnoreCase))
                {
                    found.Add((manifestPath, manifest));
                }
            }
            catch (IOException)
            {
                // Unreadable now: it is neither offered nor removed.
            }
        }

        return found.OrderBy(item => item.Item2.CreatedUtc).ToArray();
    }

    /// <summary>
    /// Removes folders of copies that were never completed or were already restored. A verified
    /// copy, and anything that cannot be read, is left alone.
    /// </summary>
    public static void RemoveFinishedAndUnfinished(string backupRoot)
    {
        foreach (var directory in SafeDirectories(backupRoot))
        {
            if (!IsValidId(Path.GetFileName(directory))) continue;
            try
            {
                var manifest = ReadManifest(Path.Combine(directory, ManifestFileName));
                if (manifest.State is StateCopying or StateRestored)
                {
                    DeleteBlocksFirst(directory);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Deletes one backup. The only place a verified copy is ever removed.</summary>
    public static bool Delete(string backupRoot, string id)
    {
        if (!IsValidId(id)) return false;
        return DeleteBlocksFirst(Path.Combine(Path.GetFullPath(backupRoot), id));
    }

    /// <summary>
    /// Deletes a backup folder starting with the blocks file. A provisioner that is restoring
    /// from it holds that file open without delete sharing, so the deletion then fails at its
    /// first step and leaves the manifest - the copy stays whole or goes whole, never half.
    /// </summary>
    private static bool DeleteBlocksFirst(string directory)
    {
        try
        {
            var blocks = Path.Combine(directory, BlocksFileName);
            if (File.Exists(blocks)) File.Delete(blocks);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return TryDeleteDirectory(directory);
    }

    /// <summary>
    /// Opens a blocks file for a verification pass without the Windows cache, so the bytes
    /// hashed are read from the disk; with the cache where the volume refuses unbuffered reads.
    /// </summary>
    private static Stream OpenForVerification(string blocksPath)
    {
        try
        {
            return new UnbufferedSequentialReader(File.OpenHandle(
                blocksPath, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering | FileOptions.SequentialScan));
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException && exception is not FileNotFoundException)
        {
            return new FileStream(blocksPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        }
    }

    /// <summary>FILE_FLAG_NO_BUFFERING, which <see cref="FileOptions"/> has no name for.</summary>
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <summary>
    /// Reads a file from its start to its end without the Windows cache: whole aligned chunks
    /// into an aligned buffer, handed out in whatever pieces the caller asks for.
    /// </summary>
    private sealed unsafe class UnbufferedSequentialReader : Stream
    {
        private const int Alignment = 4096;
        private const int ChunkBytes = 1024 * 1024;
        private readonly SafeFileHandle _handle;
        private readonly long _length;
        private byte* _buffer;
        private long _fileOffset;
        private int _available;
        private int _consumed;

        internal UnbufferedSequentialReader(SafeFileHandle handle)
        {
            _handle = handle;
            _length = RandomAccess.GetLength(handle);
            _buffer = (byte*)NativeMemory.AlignedAlloc(ChunkBytes, Alignment);
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _fileOffset - (_available - _consumed);
            set
            {
                if (value != 0) throw new NotSupportedException("This reader only starts over.");
                _fileOffset = 0;
                _available = 0;
                _consumed = 0;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> destination)
        {
            if (_consumed == _available)
            {
                if (_fileOffset >= _length) return 0;
                // A whole chunk is asked for at a chunk boundary; the end of the file returns less.
                var read = RandomAccess.Read(_handle, new Span<byte>(_buffer, ChunkBytes), _fileOffset);
                if (read <= 0) return 0;
                read = (int)Math.Min(read, _length - _fileOffset);
                _fileOffset += read;
                _available = read;
                _consumed = 0;
            }

            var count = Math.Min(destination.Length, _available - _consumed);
            new ReadOnlySpan<byte>(_buffer + _consumed, count).CopyTo(destination);
            _consumed += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            origin == SeekOrigin.Begin ? Position = offset : throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (_buffer is not null)
            {
                NativeMemory.AlignedFree(_buffer);
                _buffer = null;
            }

            if (disposing) _handle.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Resolves <paramref name="manifestPath"/> to a backup folder directly below
    /// <paramref name="backupRoot"/>: <c>&lt;root&gt;\&lt;32 hex&gt;\manifest.json</c> and nothing else.
    /// Returns the backup's id.
    /// </summary>
    public static string RequireInsideRoot(string backupRoot, string? manifestPath)
    {
        if (string.IsNullOrWhiteSpace(backupRoot) || string.IsNullOrWhiteSpace(manifestPath)
            || !Path.IsPathFullyQualified(manifestPath)
            || manifestPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw Outside();
        }

        var root = Path.GetFullPath(backupRoot).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(manifestPath);
        // The text given must already be the normalized path: no "..", no alternate spelling.
        if (!string.Equals(full, manifestPath, StringComparison.OrdinalIgnoreCase)) throw Outside();
        var directory = Path.GetDirectoryName(full);
        var id = Path.GetFileName(directory);
        if (!string.Equals(Path.GetFileName(full), ManifestFileName, StringComparison.OrdinalIgnoreCase)
            || !IsValidId(id)
            || !string.Equals(Path.GetDirectoryName(directory), root, StringComparison.OrdinalIgnoreCase))
        {
            throw Outside();
        }

        return id!;

        static StorageBackupException Outside() =>
            new(StorageBackupFailure.InvalidLocation, "The Secure Storage backup is not in DexTor's backup folder.");
    }

    /// <summary>
    /// Opens a file of backup <paramref name="id"/> for reading without following a link, and
    /// only if it really lies below <paramref name="backupRoot"/>.
    /// </summary>
    /// <remarks>
    /// The elevated provisioner reads these files from the launcher user's folder, where a link
    /// could stand in for any of them. Neither folder may be a reparse point, the file is
    /// opened with <c>FILE_FLAG_OPEN_REPARSE_POINT</c> and must be an ordinary file, and the
    /// name the kernel reports for the handle must lie below the one it reports for the root.
    /// The handle is opened without write or delete sharing: the file stays the file that was
    /// checked for as long as it is held.
    /// </remarks>
    /// <param name="unbuffered">True reads the file past the Windows cache, from its start to its end only.</param>
    public static Stream OpenGuarded(string backupRoot, string id, string fileName, bool unbuffered = false)
    {
        if (!IsValidId(id) || fileName is not (ManifestFileName or BlocksFileName))
        {
            throw Refused("it is not a backup file");
        }

        var root = Path.GetFullPath(backupRoot).TrimEnd(Path.DirectorySeparatorChar);
        var directory = Path.Combine(root, id);
        var path = Path.Combine(directory, fileName);
        foreach (var folder in new[] { root, directory })
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Refused("its folder is missing");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
            {
                throw Refused("a link stands in its path");
            }
        }

        const uint genericRead = 0x80000000;
        const uint fileReadAttributes = 0x0080;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        const uint backupSemantics = 0x02000000;
        const uint sequentialScan = 0x08000000;
        var handle = CreateFileW(@"\\?\" + path, genericRead, (uint)FileShare.Read, IntPtr.Zero, openExisting,
            openReparsePoint | sequentialScan | (unbuffered ? (uint)NoBuffering : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw Refused($"it cannot be opened (Windows error {error})");
        }

        try
        {
            var attributes = File.GetAttributes(handle);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                throw Refused("a link stands in its place");
            }

            using var rootHandle = CreateFileW(@"\\?\" + root, fileReadAttributes, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
            if (rootHandle.IsInvalid) throw Refused("its folder cannot be identified");
            var finalRoot = FinalPath(rootHandle) ?? throw Refused("its folder cannot be identified");
            var finalFile = FinalPath(handle) ?? throw Refused("it cannot be identified");
            var expected = finalRoot.TrimEnd('\\') + "\\" + id + "\\" + fileName;
            if (!string.Equals(finalFile, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw Refused("a link stands in its path");
            }

            return unbuffered ? new UnbufferedSequentialReader(handle) : new FileStream(handle, FileAccess.Read, 1024 * 1024);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        StorageBackupException Refused(string why) =>
            new(StorageBackupFailure.InvalidLocation, $"The Secure Storage backup file {fileName} was refused: {why}.");
    }

    private static bool ManifestsDescribeSameCopy(StorageBackupManifest left, StorageBackupManifest right) =>
        left.Id == right.Id
        && left.LogicalSizeBytes == right.LogicalSizeBytes
        && left.BlockSizeBytes == right.BlockSizeBytes
        && left.StoredBytes == right.StoredBytes
        && string.Equals(left.Sha256, right.Sha256, StringComparison.Ordinal)
        && left.Extents.SequenceEqual(right.Extents);

    private static void ReadBlocks(Stream blocks, Span<byte> destination)
    {
        try
        {
            blocks.ReadExactly(destination);
        }
        catch (EndOfStreamException exception)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, "The Secure Storage copy on this PC is shorter than its manifest says.", exception);
        }
    }

    /// <summary>Temp file, flush to disk, rename: a reader sees the old manifest or the new one, never a part.</summary>
    /// <remarks>
    /// Durable when it returns: the bytes are written through and flushed, the rename is asked to
    /// be written through, and the folder is flushed where Windows allows that. Returns the
    /// SHA-256 (lower-case hex) of the bytes written.
    /// </remarks>
    private static string WriteManifest(string manifestPath, StorageBackupManifest manifest)
    {
        // A "copying" manifest has no hash yet; every other state must be a consistent one.
        if (DescribeDefect(manifest) is { } defect)
        {
            throw new StorageBackupException(StorageBackupFailure.VerificationFailed, $"The Secure Storage backup manifest is not valid: {defect}.");
        }

        var temporary = $"{manifestPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            const uint replaceExisting = 0x1;
            const uint writeThrough = 0x8;
            if (!MoveFileExW(temporary, manifestPath, replaceExisting | writeThrough))
            {
                throw new IOException($"The Secure Storage backup manifest could not be put in place (Windows error {Marshal.GetLastPInvokeError()}).");
            }

            FlushDirectory(Path.GetDirectoryName(manifestPath)!);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Asks Windows to write the folder's own entries out. Not every volume allows it; that is not an error.</summary>
    private static void FlushDirectory(string directory)
    {
        const uint genericWrite = 0x40000000;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var handle = CreateFileW(@"\\?\" + directory, genericWrite, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid) FlushFileBuffers(handle);
    }

    private static void RequireFreeSpace(Func<string, long> freeSpace, string directory, long required)
    {
        long free;
        try
        {
            free = freeSpace(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new StorageBackupException(StorageBackupFailure.Io, $"The free space on this PC could not be read: {exception.Message}", exception);
        }

        if (free < required) throw NoSpace(null);
    }

    private static StorageBackupException NoSpace(Exception? inner) =>
        new(StorageBackupFailure.InsufficientSpace, "This PC does not have enough free disk space to keep Secure Storage during the update.", inner);

    private static bool IsDiskFull(IOException exception) =>
        (exception.HResult & 0xFFFF) is 112 or 39;

    private static long DefaultFreeSpace(string path) =>
        new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;

    private static string[] SafeDirectories(string root)
    {
        try
        {
            return Directory.Exists(root) ? Directory.GetDirectories(root) : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        // FILE_NAME_NORMALIZED | VOLUME_NAME_GUID: the same spelling for the root and the file.
        const uint flags = 0x0 | 0x1;
        var buffer = new char[1024];
        uint written;
        unsafe
        {
            fixed (char* pointer = buffer)
            {
                written = GetFinalPathNameByHandleW(handle, pointer, (uint)buffer.Length, flags);
            }
        }

        return written == 0 || written >= buffer.Length ? null : new string(buffer, 0, (int)written);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existingFileName, string newFileName, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffers(SafeFileHandle handle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, char* buffer, uint bufferLength, uint flags);
}
