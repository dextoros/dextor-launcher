using System.Security.Cryptography;

using DexTor.Release;

using Microsoft.Win32.SafeHandles;

namespace DexTor.Provisioner;

/// <summary>
/// The image is not the one the DexTor OS release key signed, or stopped being it.
/// </summary>
public sealed class ImageAuthenticityException(string message) : InvalidOperationException(message);

/// <summary>
/// The DexTor OS image, opened once, proven to be the one the release key's signed statement
/// describes, and held.
/// </summary>
/// <remarks>
/// <para>
/// The provisioner runs as administrator; the image, and the request that names it, lie in
/// the user's own folder, where any program of that user can replace them - also while the
/// Windows prompt is on screen. So nothing the request says about the image is believed.
/// The file is opened here, its size, SHA-256 and SHA-512 are computed from that handle in
/// one pass, the release statement the request carries must be signed by the release key
/// (checked with the same <see cref="ImageSigningKey"/> the launcher checks a download with),
/// and it must state exactly those three.
/// </para>
/// <para>
/// The handle is opened so that nobody can open the file for writing, delete it or rename
/// it, and it stays open until creation ends. Every later read - the raw write, the copy
/// for Windows, the read-back - goes through <see cref="OpenStream"/>, which reads this
/// handle: the path is never opened a second time, so a folder swapped for a link on the
/// way to it leads nowhere. The read-back at the end hashes the image once more as it
/// compares it with the stick, so the bytes that were compared are known to be the signed
/// ones.
/// </para>
/// </remarks>
internal sealed class VerifiedImage : IDisposable
{
    /// <summary>Base64 of the largest statement a request may carry.</summary>
    internal const int MaxStatementBase64Length = (ImageStatement.MaxBytes + 2) / 3 * 4;

    /// <summary>Base64 of a <c>.dxsig</c> file, which has exactly one size.</summary>
    internal const int SignatureBase64Length = (ImageSigningKey.SignatureFileBytes + 2) / 3 * 4;

    private readonly SafeFileHandle _handle;

    private VerifiedImage(SafeFileHandle handle, long length, byte[] sha256)
    {
        _handle = handle;
        Length = length;
        Sha256 = sha256;
    }

    public long Length { get; }

    /// <summary>The SHA-256 of the held file, computed here and stated by the signed statement.</summary>
    public byte[] Sha256 { get; }

    /// <summary>Opens, hashes and checks the image; throws when it is not the signed one.</summary>
    /// <param name="statementBase64">The published <c>.statement.json</c>, base64, as the request carries it.</param>
    /// <param name="signatureBase64">The published <c>.statement.json.dxsig</c>, base64, as the request carries it.</param>
    /// <param name="expectedSha256Hex">What the launcher verified; a different file is refused outright.</param>
    public static VerifiedImage Open(
        string path,
        string? statementBase64,
        string? signatureBase64,
        string? expectedSha256Hex,
        ImageSigningKey signingKey,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new InvalidOperationException("The verified DexTor OS image is missing.");
        }

        // FileShare.Read: readers are welcome, a writer or a rename is refused for as long as
        // the handle lives. An image somebody already holds open for writing fails to open.
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Deliberately not chained: the failure classifier reads Windows error codes off
            // the exception chain to describe the USB drive, and this is not about the drive.
            throw new InvalidOperationException(
                $"The DexTor OS image could not be opened for checking; close any program that is using it. ({exception.Message})");
        }

        try
        {
            var length = RandomAccess.GetLength(handle);
            var (sha256, sha512) = ComputeDigests(handle, length, progress, cancellationToken);
            if (!string.IsNullOrEmpty(expectedSha256Hex)
                && !string.Equals(Convert.ToHexString(sha256), expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new ImageAuthenticityException("The DexTor OS image hash changed before USB creation.");
            }

            var statement = Decode(statementBase64, MaxStatementBase64Length);
            var signature = Decode(signatureBase64, SignatureBase64Length);
            if (statement is null || signature is null || signingKey.VerifyStatement(statement, signature) is not { } verified)
            {
                throw new ImageAuthenticityException(
                    $"The DexTor OS image's release statement is not signed by the {signingKey.Name} key; nothing was written.");
            }

            if (!verified.Describes(length, sha256, sha512))
            {
                throw new ImageAuthenticityException(
                    $"The DexTor OS image is not the one its release statement signed by the {signingKey.Name} key describes; nothing was written.");
            }

            return new VerifiedImage(handle, length, sha256);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>A new reader over the held file. Disposing it does not release the file.</summary>
    public Stream OpenStream() => new HandleReadStream(_handle, Length);

    public void Dispose() => _handle.Dispose();

    private static byte[]? Decode(string? base64, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > maxLength)
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static (byte[] Sha256, byte[] Sha512) ComputeDigests(
        SafeFileHandle handle,
        long length,
        Action<long, long>? progress,
        CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[4 * 1024 * 1024];
        long done = 0;
        progress?.Invoke(0, length);
        while (done < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - done)), done);
            if (read <= 0)
            {
                throw new IOException("The DexTor OS image ended early while it was being checked.");
            }

            sha256.AppendData(buffer, 0, read);
            sha512.AppendData(buffer, 0, read);
            done += read;
            progress?.Invoke(done, length);
        }

        return (sha256.GetHashAndReset(), sha512.GetHashAndReset());
    }

    /// <summary>
    /// Reads the held handle at its own position; several can read the one handle at once.
    /// </summary>
    private sealed class HandleReadStream(SafeFileHandle handle, long length) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> destination)
        {
            // Filled to the end or to the end of the file: the raw disk write that follows
            // takes whole sectors only, so a short read must not reach it.
            var total = 0;
            while (total < destination.Length && Position < length)
            {
                var want = (int)Math.Min(destination.Length - total, length - Position);
                var read = RandomAccess.Read(handle, destination.Slice(total, want), Position);
                if (read <= 0) break;
                total += read;
                Position += read;
            }

            return total;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => length + offset
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
