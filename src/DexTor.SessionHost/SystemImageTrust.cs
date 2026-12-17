using System.Security.Cryptography;
using DexTor.Contracts;
using DexTor.Qemu;
using DexTor.Release;

namespace DexTor.SessionHost;

/// <summary>Why the launcher will not start DexTor OS from an image.</summary>
public enum SystemImageTrustFailure
{
    /// <summary>No copy of the image has the SHA-256 the stick records: it is damaged or was changed.</summary>
    ImageMismatch,

    /// <summary>
    /// The stick carries a release statement or its signature, and the pair is not the release
    /// key's signed statement of this image.
    /// </summary>
    SignatureInvalid,

    /// <summary>
    /// The stick carries no signed statement (the files were removed, or a launcher from before
    /// this check made the stick), this computer keeps none for the image, and dextoros.com
    /// could not be asked whether the image is the current release.
    /// </summary>
    SignatureMissingOffline,

    /// <summary>
    /// As above, but dextoros.com answered and the image is not the current release, the only
    /// one whose statement is fetched: the stick has to be created again.
    /// </summary>
    SignatureNotPublished
}

/// <summary>The image was refused; <see cref="Failure"/> says why, for a text in the wizard's language.</summary>
public sealed class SystemImageTrustException(SystemImageTrustFailure failure, string message) : VmPrelaunchException(message)
{
    public SystemImageTrustFailure Failure { get; } = failure;
}

public enum PublishedSignatureStatus
{
    Found,

    /// <summary>The site answered and has no signed statement for that image.</summary>
    NotPublished,

    /// <summary>No answer: offline, DNS, TLS, a timeout or a server error.</summary>
    Unreachable
}

/// <param name="Statement">The release statement's bytes, as published; checked by the caller, never believed.</param>
/// <param name="SignatureFile">The statement's <c>.dxsig</c> file, as published.</param>
public sealed record PublishedSignature(PublishedSignatureStatus Status, byte[]? Statement = null, byte[]? SignatureFile = null);

/// <summary>
/// Fetches the signed release statement of the image with this SHA-256 from where DexTor
/// publishes it, if it is published there.
/// </summary>
public interface ISystemImageSignatureSource
{
    Task<PublishedSignature> FetchAsync(string sha256Hex, CancellationToken cancellationToken);
}

/// <summary>Where the signed statement that let an image start was found.</summary>
public enum SystemImageSignatureOrigin
{
    Usb,
    HostCache,
    Published
}

/// <summary>
/// An image the release key's signed statement describes, held open so it stays that file until QEMU has it.
/// </summary>
public sealed class TrustedSystemImage(ResolvedSystemImage image, string sha256, SystemImageSignatureOrigin origin, IDisposable pin) : IDisposable
{
    public ResolvedSystemImage Image { get; } = image;

    public string Sha256 { get; } = sha256;

    public SystemImageSignatureOrigin SignatureOrigin { get; } = origin;

    public void Dispose() => pin.Dispose();
}

/// <summary>
/// Decides, before every start, whether the image QEMU is about to boot is one the DexTor OS
/// release key signed.
/// </summary>
/// <remarks>
/// The stick's data partition is unprotected NTFS, and the SHA-256 the launcher used to
/// compare the image with came from <c>device.json</c> on that same partition: whoever could
/// replace <c>system.img</c> could replace the hash beside it, and the operator would type
/// their storage password into the result. The release signature was checked at download
/// only.
/// <para>
/// <c>system.img</c> is a byte-for-byte copy of the downloaded image, and the release key
/// signs (DXSIG1: Ed25519 and ML-DSA-65, both required) a release statement of that file - its
/// size, SHA-256 and SHA-512 - so the same signed statement describes the copy on the stick.
/// Here the launcher reads the image it is about to boot itself, once, for all three, and
/// starts it only if a statement the release key (compiled into the launcher) signed states
/// exactly those. The statement's name and version are not looked at: nothing was asked for
/// here, and a statement of another image simply does not describe this one. The hash in
/// <c>device.json</c> is only a hint for which copy to use; nothing on the stick is trusted
/// for the decision. The pair - <c>system.img.statement.json</c> and
/// <c>system.img.statement.json.dxsig</c> - is looked for on the stick, then among the pairs
/// this computer kept from downloads, then on dextoros.com, which is asked for the current
/// release's only; one found elsewhere is written back to the stick, which repairs a stick
/// whose files were deleted. A stick made by a launcher from before this check is not
/// migrated: when none of those places has its image's statement, it is created again; a
/// signature file of the earlier, retired scheme beside the image is never read. There is no
/// path that starts an image without a valid signed statement: a missing, unreadable or
/// foreign one refuses the start.
/// </para>
/// <para>
/// What this proves: the system image QEMU boots - its boot loader, kernel, initramfs and
/// root file system are all inside that one read-only file - is a DexTor OS release. What it
/// does not: that it is the <em>newest</em> release (an older signed image with its own
/// statement passes), anything about <c>data.img</c> (the operator's encrypted storage, which
/// the guest unlocks and checks), or about the stick's own boot partitions, which QEMU never
/// reads and which matter only when a computer is booted from the stick directly.
/// </para>
/// </remarks>
public sealed class SystemImageTrust
{
    /// <summary>Appended to the image's path: <c>DEXTOR\system\slot-a\system.img.statement.json</c>.</summary>
    public const string StatementSuffix = ImageSigningKey.StatementSuffix;

    /// <summary>Appended to the image's path: <c>DEXTOR\system\slot-a\system.img.statement.json.dxsig</c>.</summary>
    public const string SignatureSuffix = ImageSigningKey.SignatureSuffix;

    private static readonly TimeSpan PublishedFetchTimeout = TimeSpan.FromSeconds(20);

    private readonly ImageSigningKey _key;
    private readonly Func<string> _hostCacheDirectory;
    private readonly ISystemImageSignatureSource? _published;

    /// <param name="hostCacheDirectory">Where downloaded images and their signed statements are kept on this computer.</param>
    public SystemImageTrust(ImageSigningKey key, Func<string> hostCacheDirectory, ISystemImageSignatureSource? published)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(hostCacheDirectory);
        _key = key;
        _hostCacheDirectory = hostCacheDirectory;
        _published = published;
    }

    /// <summary>The release key, the launcher's own cache and no network; <paramref name="published"/> adds dextoros.com.</summary>
    public static SystemImageTrust ForRelease(ISystemImageSignatureSource? published) =>
        new(ImageSigningKey.Release, static () => DexTorStorage.LiveImage, published);

    /// <summary>
    /// The image to boot - the copy in this computer's cache when it is the stick's image,
    /// otherwise the stick's - once a statement the release key signed is found to describe it.
    /// </summary>
    /// <exception cref="SystemImageTrustException">No copy can be shown to be a signed release.</exception>
    public async Task<TrustedSystemImage> ResolveAsync(string usbRoot, SessionStartRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var expected = request.ExpectedSystemImageSha256;
        if (expected is not { Length: 64 } || !expected.All(Uri.IsHexDigit))
        {
            throw new VmPrelaunchException("The expected system image SHA-256 is invalid.");
        }

        var root = Path.GetFullPath(usbRoot);
        var usbRelative = Path.GetRelativePath(root, Path.GetFullPath(request.UsbSystemImagePath));
        var (image, digests, pin) = OpenImage(root, usbRelative, expected, cancellationToken);
        try
        {
            var origin = await FindStatementAsync(root, usbRelative, digests, cancellationToken).ConfigureAwait(false);
            return new TrustedSystemImage(image, digests.Sha256Hex, origin, pin);
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Puts the signed statement this computer kept for the image with <paramref name="sha256Hex"/>
    /// next to a stick's image, as creation does. False when none is kept or the stick refused
    /// it; the first start then looks again.
    /// </summary>
    /// <remarks>
    /// The image on the stick is not read here; the statement is picked by its SHA-256 alone.
    /// Nothing is decided by that: every start checks the pair against the whole image.
    /// </remarks>
    public bool TryInstallFromHostCache(string usbRoot, string usbSystemImagePath, string sha256Hex)
    {
        try
        {
            var root = Path.GetFullPath(usbRoot);
            var relative = Path.GetRelativePath(root, Path.GetFullPath(usbSystemImagePath));
            return FindInHostCache(statement => string.Equals(statement.Sha256, sha256Hex, StringComparison.OrdinalIgnoreCase)) is { } pair
                && TryStoreOnUsb(root, relative, pair);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The file a download keeps an image's release statement in, next to the image in the cache.</summary>
    public static string HostStatementPathFor(string cachedImagePath) => cachedImagePath + StatementSuffix;

    /// <summary>The file a download keeps the statement's signature in, next to the image in the cache.</summary>
    public static string HostSignaturePathFor(string cachedImagePath) => cachedImagePath + SignatureSuffix;

    /// <summary>A release statement and its <c>.dxsig</c> file, as read; nothing about them is believed yet.</summary>
    private sealed record StatementPair(byte[] Statement, byte[] SignatureFile);

    /// <summary>Size and digests of the image, computed here through the handle QEMU's file stays pinned by.</summary>
    private sealed record ImageDigests(long Size, byte[] Sha256, byte[] Sha512)
    {
        internal string Sha256Hex => Convert.ToHexStringLower(Sha256);
    }

    private (ResolvedSystemImage Image, ImageDigests Digests, FileStream Pin) OpenImage(string root, string usbRelative, string expected, CancellationToken cancellationToken)
    {
        // The copy on this computer's disk reads many times faster than the stick, and is
        // used when it is the stick's image. It is hashed once, through the handle that
        // then stays open, so the bytes hashed are the bytes QEMU reads.
        foreach (var cached in CachedImages())
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                var digests = ComputeDigests(stream, cancellationToken);
                if (Sha256Equals(digests, expected))
                {
                    var pinned = stream;
                    stream = null;
                    return (new ResolvedSystemImage(Path.GetFullPath(cached), SystemImageLocation.TemporaryCache), digests, pinned);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Being downloaded or checked by something else: the stick's copy serves.
            }
            finally
            {
                stream?.Dispose();
            }
        }

        var usb = UsbPathGuard.OpenPinned(root, usbRelative, shareWrite: false);
        try
        {
            var digests = ComputeDigests(usb, cancellationToken);
            if (!Sha256Equals(digests, expected))
            {
                throw new SystemImageTrustException(
                    SystemImageTrustFailure.ImageMismatch,
                    "The system image on the DexTor USB does not match the SHA-256 recorded for it: it is damaged or was changed.");
            }

            return (new ResolvedSystemImage(Path.GetFullPath(Path.Combine(root, usbRelative)), SystemImageLocation.UsbFallback), digests, usb);
        }
        catch
        {
            usb.Dispose();
            throw;
        }
    }

    private async Task<SystemImageSignatureOrigin> FindStatementAsync(string root, string usbRelative, ImageDigests image, CancellationToken cancellationToken)
    {
        var onUsb = ReadUsbPair(root, usbRelative, out var usbPairPresent);
        if (onUsb is not null && Describes(onUsb, image))
        {
            return SystemImageSignatureOrigin.Usb;
        }

        if (FindInHostCache(statement => statement.Describes(image.Size, image.Sha256, image.Sha512)) is { } kept)
        {
            TryStoreOnUsb(root, usbRelative, kept);
            return SystemImageSignatureOrigin.HostCache;
        }

        var published = new PublishedSignature(PublishedSignatureStatus.Unreachable);
        if (_published is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PublishedFetchTimeout);
            try
            {
                published = await _published.FetchAsync(image.Sha256Hex, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                published = new PublishedSignature(PublishedSignatureStatus.Unreachable);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                published = new PublishedSignature(PublishedSignatureStatus.Unreachable);
            }

            // What the site sent is checked like any other pair: the site is where it is
            // fetched from, not what is trusted.
            if (published is { Status: PublishedSignatureStatus.Found, Statement: { } statement, SignatureFile: { } signature }
                && new StatementPair(statement, signature) is var fetched
                && Describes(fetched, image))
            {
                TryStoreOnUsb(root, usbRelative, fetched);
                return SystemImageSignatureOrigin.Published;
            }
        }

        if (usbPairPresent)
        {
            throw new SystemImageTrustException(
                SystemImageTrustFailure.SignatureInvalid,
                $"The release statement on the DexTor USB is not the {_key.Name} key's signed statement of the system image on it.");
        }

        throw published.Status == PublishedSignatureStatus.Unreachable
            ? new SystemImageTrustException(
                SystemImageTrustFailure.SignatureMissingOffline,
                "The DexTor USB carries no signed release statement for its system image, and dextoros.com could not be reached to look for the current release's.")
            : new SystemImageTrustException(
                SystemImageTrustFailure.SignatureNotPublished,
                "The DexTor USB carries no signed release statement for its system image, and it is not the current release, whose statement dextoros.com publishes: create the DexTor USB again with this launcher.");
    }

    /// <summary>Whether the release key signed this statement and it states exactly this image's size and digests.</summary>
    private bool Describes(StatementPair pair, ImageDigests image) =>
        _key.VerifyStatement(pair.Statement, pair.SignatureFile) is { } statement
        && statement.Describes(image.Size, image.Sha256, image.Sha512);

    private string[] CachedImages()
    {
        try
        {
            var directory = _hostCacheDirectory();
            return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.iso") : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// A pair kept from a download whose statement the release key signed and
    /// <paramref name="matches"/> accepts, if any.
    /// </summary>
    private StatementPair? FindInHostCache(Func<ImageStatement, bool> matches)
    {
        try
        {
            var directory = _hostCacheDirectory();
            if (!Directory.Exists(directory)) return null;
            foreach (var statementPath in Directory.GetFiles(directory, "*" + StatementSuffix))
            {
                // Only a name that ends exactly so is a statement, whatever the pattern matched.
                if (!statementPath.EndsWith(StatementSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                var statementFile = ReadSmallFile(statementPath, ImageStatement.MaxBytes);
                var signatureFile = ReadSmallFile(statementPath[..^StatementSuffix.Length] + SignatureSuffix, ImageSigningKey.SignatureFileBytes);
                if (statementFile is null || signatureFile is null) continue;
                if (_key.VerifyStatement(statementFile, signatureFile) is { } statement && matches(statement))
                {
                    return new StatementPair(statementFile, signatureFile);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>
    /// The pair beside the image on the stick, or null when either file is missing, too large
    /// or unreadable. <paramref name="present"/> says whether the stick carries a signature
    /// at all: one without its statement is a signature that does not hold, a statement
    /// without its signature is no signature.
    /// </summary>
    private static StatementPair? ReadUsbPair(string root, string usbRelative, out bool present)
    {
        present = IsPresent(root, usbRelative + SignatureSuffix);
        if (!present || !IsPresent(root, usbRelative + StatementSuffix)) return null;
        var statement = ReadUsbFile(root, usbRelative + StatementSuffix, ImageStatement.MaxBytes);
        var signature = ReadUsbFile(root, usbRelative + SignatureSuffix, ImageSigningKey.SignatureFileBytes);
        return statement is null || signature is null ? null : new StatementPair(statement, signature);
    }

    private static bool IsPresent(string root, string relative) =>
        File.Exists(Path.Combine(root, relative)) || UsbPathGuard.IsReparsePoint(Path.Combine(root, relative));

    private static byte[]? ReadUsbFile(string root, string relative, int maxBytes)
    {
        try
        {
            using var stream = UsbPathGuard.Open(root, relative, FileAccess.Read, FileShare.Read);
            if (stream.Length == 0 || stream.Length > maxBytes) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or VmPrelaunchException)
        {
            // A link, or unreadable: as good as a pair that does not hold.
            return null;
        }
    }

    /// <summary>
    /// Writes the statement and its signature next to the image, each through a new file that
    /// is then renamed over the old one - so nothing already at either name, a link included,
    /// is written through.
    /// </summary>
    private static bool TryStoreOnUsb(string root, string usbRelative, StatementPair pair)
    {
        try
        {
            // Confirms the image's folder is really on the stick before anything is created in it.
            var image = UsbPathGuard.ResolveFile(root, usbRelative);
            return TryReplaceFile(image + StatementSuffix, pair.Statement)
                && TryReplaceFile(image + SignatureSuffix, pair.SignatureFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or VmPrelaunchException)
        {
            return false;
        }
    }

    private static bool TryReplaceFile(string destination, byte[] content)
    {
        var temporary = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, destination, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A write-protected or full stick: the start goes on, and the next one looks again.
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            return false;
        }
    }

    private static byte[]? ReadSmallFile(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length > 0 && info.Length <= maxBytes ? File.ReadAllBytes(path) : null;
    }

    private static bool Sha256Equals(ImageDigests digests, string expectedHex) =>
        string.Equals(digests.Sha256Hex, expectedHex, StringComparison.OrdinalIgnoreCase);

    /// <summary>Size, SHA-256 and SHA-512 of the whole file, in one pass through this handle.</summary>
    private static ImageDigests ComputeDigests(FileStream stream, CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[4 * 1024 * 1024];
        stream.Position = 0;
        long size = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sha256.AppendData(buffer, 0, read);
            sha512.AppendData(buffer, 0, read);
            size += read;
        }

        return new ImageDigests(size, sha256.GetHashAndReset(), sha512.GetHashAndReset());
    }
}
