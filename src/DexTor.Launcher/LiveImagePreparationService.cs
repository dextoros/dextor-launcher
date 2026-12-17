using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DexTor.Contracts;
using DexTor.Release;

namespace DexTor.Launcher;

/// <summary>Where the image, its release statement and the statement's signature are published.</summary>
public sealed record LiveImageSourceInfo(
    string SourceUrl,
    string StatementUrl,
    string SignatureUrl,
    string SourceFileName);

public sealed record LiveImagePreparationProgress(
    long BytesDownloaded,
    long? TotalBytes,
    double? BytesPerSecond,
    TimeSpan? EstimatedRemaining,
    string Stage);

/// <param name="SigningKey">The key the image was found signed with, "DexTor OS Release · 2A91 41FA ...".</param>
/// <param name="SignatureBase64">
/// The statement's <c>.dxsig</c> file that was verified, base64 of its exact bytes, for the
/// elevated USB provisioner to check again itself.
/// </param>
/// <param name="StatementBase64">The release statement that was verified, base64 of its exact bytes.</param>
public sealed record LiveImagePreparationResult(
    bool Success,
    string? SourceUrl,
    string? LocalImagePath,
    string? SourceSha256,
    long SourceSizeBytes = 0,
    string? ErrorMessage = null,
    string? ErrorMessageKey = null,
    IReadOnlyDictionary<string, string>? ErrorMessageArgs = null,
    string? SigningKey = null,
    string? SignatureBase64 = null,
    string? StatementBase64 = null);

public sealed record LiveImageCacheInspectionResult(
    bool Success,
    bool IsReady,
    string CacheRoot,
    string? SourceUrl,
    string? LocalImagePath,
    string? SourceSha256,
    long SourceSizeBytes = 0,
    string? ErrorMessage = null,
    string? ErrorMessageKey = null,
    string? SigningKey = null,
    string? SignatureBase64 = null,
    string? StatementBase64 = null);

/// <summary>
/// Fetches the current DexTor OS image into the cache and proves it is the one the release key
/// signed.
/// </summary>
/// <remarks>
/// Next to the image the server publishes its release statement (<c>.statement.json</c>: name,
/// version, size, SHA-256 and SHA-512 of the image) and the release key's DXSIG1 signature of
/// it (<c>.statement.json.dxsig</c>). Both are fetched and the signature is checked before
/// anything is downloaded - a release whose signature does not hold is not worth 2 GB of the
/// operator's connection - and the statement must name exactly the file and the version
/// lastversion.link offered, so a genuine statement of another release cannot be passed off
/// for this one. The image is then kept only if its size, SHA-256 and SHA-512, computed here,
/// are all the statement's. A missing statement or signature refuses the image; there is no
/// other way for one to be accepted.
/// </remarks>
public sealed class LiveImagePreparationService
{
    public const string LiveImageSourceIndexUrl = "https://dextoros.com/public/lastversion.link";
    public const string StageResolveIndex = "launcher.create.live_image.prepare.status.resolve";
    public const string StageResolveIntegrity = "launcher.create.live_image.prepare.status.resolve_integrity";
    public const string StageVerifyCache = "launcher.create.live_image.prepare.status.verify_cache";
    public const string StageDownload = "launcher.create.live_image.prepare.status.downloading";
    public const string StageResume = "launcher.create.live_image.prepare.status.resuming";
    public const string StageVerifySha256 = "launcher.create.live_image.prepare.status.verify_sha256";
    private const string FailureMessageKey = "launcher.create.live_image.prepare.failed";

    /// <summary>The image could not be fetched: no connection, the server refused, the download broke off.</summary>
    public const string DownloadFailedKey = "launcher.create.live_image.prepare.failed_download";

    /// <summary>
    /// The image arrived but its size, SHA-256 or SHA-512 is not the signed statement's; it was
    /// deleted.
    /// </summary>
    public const string ChecksumFailedKey = "launcher.create.live_image.prepare.failed_checksum";

    /// <summary>
    /// The release statement or its signature is missing, the signature does not hold, or the
    /// statement is not of the file and version offered; any cached copy of the image was
    /// deleted.
    /// </summary>
    public const string SignatureFailedKey = "launcher.create.live_image.prepare.failed_signature";

    /// <summary>The disk holding the cache has no room for the image ({drive}, {needed}, {available}).</summary>
    public const string NoSpaceKey = "launcher.create.live_image.prepare.failed_space";

    /// <summary>
    /// lastversion.link names an address the launcher may not download from - anything but
    /// https://dextoros.com (see <see cref="ImageSourcePolicy"/>); nothing was requested from it.
    /// </summary>
    public const string UntrustedSourceKey = "launcher.create.live_image.prepare.failed_source";

    /// <summary>
    /// The release index offers an image older than one this installation has already verified
    /// (see <see cref="ImageVersionLedger"/>); nothing was downloaded and the cache was left alone.
    /// </summary>
    public const string RollbackKey = "launcher.create.live_image.prepare.failed_rollback";

    private readonly HttpClient _httpClient;
    private readonly ImageSigningKey _signingKey;
    private readonly ImageVersionLedger _versionLedger;

    public LiveImagePreparationService(
        HttpClient? httpClient = null,
        ImageSigningKey? signingKey = null,
        ImageVersionLedger? versionLedger = null)
    {
        // No redirect is followed: one could lead away from dextoros.com.
        _httpClient = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = ImageDownloadLimits.ConnectTimeout
        });
        _signingKey = signingKey ?? ImageSigningKey.Release;
        _versionLedger = versionLedger ?? ImageVersionLedger.ForCurrentUser();
    }

    /// <summary>The ceiling on the image's size; lowered by tests only.</summary>
    internal long MaxImageBytes { get; init; } = ImageDownloadLimits.MaxImageBytes;

    /// <summary>How long a small answer may take; shortened by tests only.</summary>
    internal TimeSpan SmallResponseTimeout { get; init; } = ImageDownloadLimits.SmallResponseTimeout;

    /// <summary>How long the image download may stand still; shortened by tests only.</summary>
    internal TimeSpan StallTimeout { get; init; } = ImageDownloadLimits.StallTimeout;

    /// <summary>"DexTor OS Release · 2A91 41FA ...", for the details on step 3.</summary>
    public string SigningKeyDescription => $"{_signingKey.Name} · {_signingKey.ShortFingerprint}";

    /// <summary>
    /// Asks the server which image is current, without downloading it and without touching the
    /// cache: the index, then the release statement and its signature by the release key. Null
    /// for anything short of a verified answer - no connection, a server error, an address or
    /// file name the launcher will not use, a signature that does not hold.
    /// </summary>
    /// <remarks>
    /// For the update check at start, which must never stand between the person and the DexTor
    /// OS they already have; so it reports no reason and raises no error.
    /// </remarks>
    public async Task<PublishedRelease?> QueryPublishedReleaseAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var offer = await ResolveIndexAsync(LiveImageSourceIndexUrl, cancellationToken);
            if (offer.Source is not { } sourceInfo)
            {
                return null;
            }

            var integrity = await ResolveIntegrityAsync(sourceInfo, cancellationToken);
            if (integrity.FailureKey is not null || integrity.Sha256 is not { Length: 64 } sha256)
            {
                return null;
            }

            var verdict = _versionLedger.Check(sourceInfo.SourceFileName, sha256);
            return new PublishedRelease(
                sourceInfo.SourceFileName,
                sha256,
                ImageVersion.TryParseFromFileName(sourceInfo.SourceFileName),
                verdict.Accepted);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    public async Task<LiveImageCacheInspectionResult> InspectCacheFromIndexAsync(
        string cacheRoot,
        IProgress<LiveImagePreparationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(cacheRoot))
            {
                return CacheInspectionFailure(cacheRoot, "Cache root is required.");
            }

            EnsureCacheIsWritable(cacheRoot);

            progress?.Report(new LiveImagePreparationProgress(0, null, null, null, StageResolveIndex));
            var offer = await ResolveIndexAsync(LiveImageSourceIndexUrl, cancellationToken);
            if (offer.Rejection == IndexRejection.UntrustedAddress)
            {
                return CacheInspectionFailure(cacheRoot, UntrustedSourceMessage(offer.Address!), offer.Address, UntrustedSourceKey);
            }

            if (offer.Source is not { } sourceInfo)
            {
                return CacheInspectionFailure(cacheRoot, RejectionMessage(offer.Rejection));
            }

            progress?.Report(new LiveImagePreparationProgress(0, null, null, null, StageResolveIntegrity));
            var integrity = await ResolveIntegrityAsync(sourceInfo, cancellationToken);
            var destinationPath = Path.Combine(cacheRoot, sourceInfo.SourceFileName);
            if (integrity.FailureKey is { } failureKey)
            {
                if (failureKey == SignatureFailedKey) DiscardImage(destinationPath);
                return CacheInspectionFailure(cacheRoot, integrity.Message!, sourceInfo.SourceUrl, failureKey);
            }

            // Before anything in the cache is touched: an index that points back at an older
            // release must not cost the person the newer image they already have.
            var verdict = _versionLedger.Check(sourceInfo.SourceFileName, integrity.Sha256!);
            if (!verdict.Accepted)
            {
                return CacheInspectionFailure(cacheRoot, RollbackMessage(sourceInfo, verdict), sourceInfo.SourceUrl, RollbackKey);
            }

            KeepStatement(destinationPath, integrity);
            // Earlier versions are superseded as soon as the current one is known.
            TemporaryCacheCleaner.RemoveOtherImages(cacheRoot, sourceInfo.SourceFileName);
            if (!File.Exists(destinationPath))
            {
                return new LiveImageCacheInspectionResult(
                    true,
                    false,
                    cacheRoot,
                    sourceInfo.SourceUrl,
                    destinationPath,
                    null);
            }

            if (await VerifyCachedImageAsync(destinationPath, sourceInfo.SourceFileName, progress, cancellationToken) is not { } cached)
            {
                return new LiveImageCacheInspectionResult(
                    true,
                    false,
                    cacheRoot,
                    sourceInfo.SourceUrl,
                    destinationPath,
                    null,
                    new FileInfo(destinationPath).Length);
            }

            _versionLedger.Record(sourceInfo.SourceFileName, cached.Sha256Hex);
            return new LiveImageCacheInspectionResult(
                true,
                true,
                cacheRoot,
                sourceInfo.SourceUrl,
                destinationPath,
                cached.Sha256Hex,
                cached.Size,
                SigningKey: SigningKeyDescription,
                SignatureBase64: integrity.SignatureBase64,
                StatementBase64: integrity.StatementBase64);
        }
        catch (TaskCanceledException)
        {
            return CacheInspectionFailure(cacheRoot, "ISO cache inspection was cancelled.");
        }
        catch (Exception exception)
        {
            return CacheInspectionFailure(cacheRoot, exception.Message);
        }
    }

    public async Task<LiveImagePreparationResult> PrepareFromIndexAsync(
        string cacheRoot,
        IProgress<LiveImagePreparationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(cacheRoot))
            {
                return new LiveImagePreparationResult(
                    false,
                    null,
                    null,
                    null,
                    0,
                    "Cache root is required.",
                    FailureMessageKey);
            }

            Directory.CreateDirectory(cacheRoot);

            progress?.Report(new LiveImagePreparationProgress(0, null, null, null, StageResolveIndex));
            var offer = await ResolveIndexAsync(LiveImageSourceIndexUrl, cancellationToken);
            if (offer.Rejection == IndexRejection.UntrustedAddress)
            {
                return new LiveImagePreparationResult(
                    false,
                    offer.Address,
                    null,
                    null,
                    0,
                    UntrustedSourceMessage(offer.Address!),
                    UntrustedSourceKey);
            }

            if (offer.Source is not { } sourceInfo)
            {
                return new LiveImagePreparationResult(
                    false,
                    null,
                    null,
                    null,
                    0,
                    RejectionMessage(offer.Rejection),
                    DownloadFailedKey);
            }

            progress?.Report(new LiveImagePreparationProgress(0, null, null, null, StageResolveIntegrity));
            var integrity = await ResolveIntegrityAsync(sourceInfo, cancellationToken);
            var destinationPath = Path.Combine(cacheRoot, sourceInfo.SourceFileName);
            if (integrity.FailureKey is { } failureKey)
            {
                if (failureKey == SignatureFailedKey) DiscardImage(destinationPath);
                return new LiveImagePreparationResult(
                    false,
                    sourceInfo.SourceUrl,
                    null,
                    null,
                    0,
                    integrity.Message,
                    failureKey);
            }

            var verdict = _versionLedger.Check(sourceInfo.SourceFileName, integrity.Sha256!);
            if (!verdict.Accepted)
            {
                return new LiveImagePreparationResult(
                    false,
                    sourceInfo.SourceUrl,
                    null,
                    null,
                    0,
                    RollbackMessage(sourceInfo, verdict),
                    RollbackKey);
            }

            KeepStatement(destinationPath, integrity);
            TemporaryCacheCleaner.RemoveOtherImages(cacheRoot, sourceInfo.SourceFileName);
            if (await TryUseCachedImageAsync(destinationPath, sourceInfo.SourceFileName, progress, cancellationToken) is { } cached)
            {
                _versionLedger.Record(sourceInfo.SourceFileName, cached.Sha256Hex);
                return new LiveImagePreparationResult(
                    true,
                    sourceInfo.SourceUrl,
                    destinationPath,
                    cached.Sha256Hex,
                    cached.Size,
                    SigningKey: SigningKeyDescription,
                    SignatureBase64: integrity.SignatureBase64,
                    StatementBase64: integrity.StatementBase64);
            }

            progress?.Report(new LiveImagePreparationProgress(0, null, null, null, StageDownload));
            var download = await DownloadWithProgressAsync(sourceInfo.SourceUrl, destinationPath, progress, cancellationToken);
            if (download.NoSpace is { } space)
            {
                return new LiveImagePreparationResult(
                    false,
                    sourceInfo.SourceUrl,
                    null,
                    null,
                    0,
                    "Not enough free space for the ISO image.",
                    NoSpaceKey,
                    space);
            }

            if (!download.Success)
            {
                return new LiveImagePreparationResult(
                    false,
                    sourceInfo.SourceUrl,
                    null,
                    null,
                    0,
                    download.Reason ?? "Could not download ISO image.",
                    DownloadFailedKey);
            }

            // Size, SHA-256 and SHA-512 of the file as it now lies in the cache, in one pass:
            // a resumed download is judged on the whole file, not on what this attempt added.
            var downloaded = await ComputeDigestsAsync(destinationPath, progress, StageVerifySha256, cancellationToken);
            if (!integrity.Statement!.Describes(downloaded.Size, downloaded.Sha256, downloaded.Sha512))
            {
                TryDelete(destinationPath);
                return new LiveImagePreparationResult(
                    false,
                    sourceInfo.SourceUrl,
                    null,
                    null,
                    0,
                    "The ISO's size, SHA-256 or SHA-512 does not match its signed release statement.",
                    ChecksumFailedKey);
            }

            _versionLedger.Record(sourceInfo.SourceFileName, downloaded.Sha256Hex);
            return new LiveImagePreparationResult(
                true,
                sourceInfo.SourceUrl,
                destinationPath,
                downloaded.Sha256Hex,
                downloaded.Size,
                SigningKey: SigningKeyDescription,
                SignatureBase64: integrity.SignatureBase64,
                StatementBase64: integrity.StatementBase64);
        }
        catch (TaskCanceledException)
        {
            return new LiveImagePreparationResult(
                false,
                null,
                null,
                null,
                0,
                "ISO preparation was cancelled.",
                FailureMessageKey);
        }
        catch (Exception exception)
        {
            return new LiveImagePreparationResult(
                false,
                null,
                null,
                null,
                0,
                exception.Message,
                FailureMessageKey);
        }
    }

    /// <summary>Why the release index's line is not an image the launcher will fetch.</summary>
    internal enum IndexRejection
    {
        None,

        /// <summary>No line, not an address, or not an http(s) one.</summary>
        Malformed,

        /// <summary>An address, but not https://dextoros.com (see <see cref="ImageSourcePolicy"/>).</summary>
        UntrustedAddress,

        /// <summary>On dextoros.com, but the file is not one the cache may hold (see <see cref="ImageFileName"/>).</summary>
        UnacceptableFile,

        /// <summary>The index itself is larger than an index is (see <see cref="ImageDownloadLimits"/>).</summary>
        TooLarge
    }

    /// <summary>What the release index offers: the image to fetch, or why not and which address it named.</summary>
    internal sealed record IndexOffer(LiveImageSourceInfo? Source, IndexRejection Rejection, string? Address);

    /// <summary>
    /// The image the release index names, with where its statement and signature are; null when the
    /// index does not name an image this launcher will fetch.
    /// </summary>
    /// <remarks>
    /// Only an address <see cref="ImageSourcePolicy"/> trusts - https://dextoros.com, default
    /// port, no credentials - comes out of the parser, with no query or fragment and a file name
    /// <see cref="ImageFileName"/> accepts. http is refused here already, not only by the policy
    /// check before the download.
    /// </remarks>
    public static LiveImageSourceInfo? ParseSourceInfo(string indexText) => ParseIndex(indexText).Source;

    internal static IndexOffer ParseIndex(string? indexText)
    {
        var line = (indexText ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Trim('﻿'))
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));

        if (string.IsNullOrWhiteSpace(line)
            || !Uri.TryCreate(line, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new IndexOffer(null, IndexRejection.Malformed, null);
        }

        // http, another host, a port or credentials: named in the error, never requested.
        if (!ImageSourcePolicy.IsTrusted(uri))
        {
            return new IndexOffer(null, IndexRejection.UntrustedAddress, uri.ToString());
        }

        // The name is taken from the address as written - still percent-encoded - so an encoded
        // separator cannot turn into a path; ImageFileName refuses the percent sign.
        var absolutePath = uri.AbsolutePath;
        var fileName = absolutePath[(absolutePath.LastIndexOf('/') + 1)..];
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !ImageFileName.IsAcceptable(fileName))
        {
            return new IndexOffer(null, IndexRejection.UnacceptableFile, uri.ToString());
        }

        var path = uri.GetLeftPart(UriPartial.Path);
        return new IndexOffer(
            new LiveImageSourceInfo(path, path + ImageSigningKey.StatementSuffix, path + ImageSigningKey.SignatureSuffix, fileName),
            IndexRejection.None,
            path);
    }

    private static string RejectionMessage(IndexRejection rejection) => rejection switch
    {
        IndexRejection.UnacceptableFile => "The release index names a file that is not a DexTor OS image (.iso); nothing was downloaded.",
        IndexRejection.TooLarge => "The release index is larger than a release index is; nothing was downloaded.",
        _ => "Could not resolve ISO source URL."
    };

    private static string RollbackMessage(LiveImageSourceInfo source, ImageVersionVerdict verdict) =>
        $"The release index offers {source.SourceFileName} (version {verdict.Offered?.ToString() ?? "unknown"}), "
        + $"but DexTor OS {verdict.Highest} has already been verified on this computer; nothing was downloaded.";

    private static void EnsureCacheIsWritable(string cacheRoot)
    {
        Directory.CreateDirectory(cacheRoot);
        var probePath = Path.Combine(cacheRoot, $".write-test-{Guid.NewGuid():N}.tmp");
        try
        {
            using var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.WriteByte(0);
        }
        finally
        {
            TryDelete(probePath);
        }
    }

    private static LiveImageCacheInspectionResult CacheInspectionFailure(
        string? cacheRoot,
        string message,
        string? sourceUrl = null,
        string? messageKey = null)
    {
        return new LiveImageCacheInspectionResult(
            false,
            false,
            cacheRoot ?? string.Empty,
            sourceUrl,
            null,
            null,
            0,
            message,
            messageKey ?? FailureMessageKey);
    }

    private static string UntrustedSourceMessage(string address) =>
        $"The image is offered from {address}, not from https://{ImageSourcePolicy.TrustedHost}; nothing was downloaded.";

    private async Task<IndexOffer> ResolveIndexAsync(string indexUrl, CancellationToken cancellationToken)
    {
        var response = await FetchSmallAsync(indexUrl, ImageDownloadLimits.MaxIndexBytes, cancellationToken);
        if (!response.IsSuccess)
        {
            throw new HttpRequestException($"The release index answered {(int)response.Status}.");
        }

        return response.Body is null
            ? new IndexOffer(null, IndexRejection.TooLarge, null)
            : ParseIndex(Encoding.UTF8.GetString(response.Body));
    }

    /// <summary>A small answer: its status and, when it succeeded and fitted the limit, its bytes.</summary>
    private sealed record SmallResponse(HttpStatusCode Status, byte[]? Body)
    {
        internal bool IsSuccess => (int)Status is >= 200 and <= 299;
    }

    /// <summary>
    /// Fetches the index, the statement or its signature: at most <paramref name="maxBytes"/> are read and
    /// the whole exchange has <see cref="SmallResponseTimeout"/>. A longer answer comes back with
    /// no body.
    /// </summary>
    /// <remarks>
    /// Every request of this service goes through here or through the image download, and both
    /// refuse an address <see cref="ImageSourcePolicy"/> does not trust, whatever led to it.
    /// </remarks>
    private async Task<SmallResponse> FetchSmallAsync(string url, int maxBytes, CancellationToken cancellationToken)
    {
        EnsureTrusted(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SmallResponseTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes)
            {
                return new SmallResponse(response.StatusCode, null);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[maxBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length
                && (read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeout.Token)) > 0)
            {
                total += read;
            }

            return new SmallResponse(response.StatusCode, total > maxBytes ? null : buffer[..total]);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException(
                $"{new Uri(url).AbsolutePath} was not answered within {SmallResponseTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} seconds.");
        }
    }

    private static void EnsureTrusted(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !ImageSourcePolicy.IsTrusted(uri))
        {
            throw new InvalidOperationException($"Refusing to request {url}: not https://{ImageSourcePolicy.TrustedHost}.");
        }
    }

    /// <summary>The release statement once the release key's signature of it holds, or why not.</summary>
    /// <remarks>
    /// The statement and its signature are fetched once and held here as the bytes that were
    /// verified. The pair kept beside the cached image (<see cref="KeepStatement"/>) and the
    /// text handed to the USB provisioner are both made from these bytes.
    /// </remarks>
    private sealed record PublishedIntegrity(
        ImageStatement? Statement,
        string? FailureKey,
        string? Message,
        byte[]? StatementBytes = null,
        byte[]? SignatureFile = null)
    {
        internal string? Sha256 => Statement?.Sha256;

        internal string? StatementBase64 => StatementBytes is null ? null : Convert.ToBase64String(StatementBytes);

        internal string? SignatureBase64 => SignatureFile is null ? null : Convert.ToBase64String(SignatureFile);
    }

    /// <summary>
    /// Keeps the verified statement and its signature next to the cached image, as
    /// <c>image.iso.statement.json</c> and <c>image.iso.statement.json.dxsig</c>.
    /// </summary>
    /// <remarks>
    /// The stick gets a copy of them at creation, and every start checks the image against
    /// them (SystemImageTrust): the pair has to outlive the download for that. It is kept
    /// when a newer image replaces this one, so a stick still carrying the older image can
    /// be given its pair later. The cached image itself is used only with its pair.
    /// </remarks>
    private static void KeepStatement(string destinationPath, PublishedIntegrity integrity)
    {
        if (integrity is not { StatementBytes: { } statement, SignatureFile: { } signature }) return;
        try
        {
            File.WriteAllBytes(DexTor.SessionHost.SystemImageTrust.HostStatementPathFor(destinationPath), statement);
            File.WriteAllBytes(DexTor.SessionHost.SystemImageTrust.HostSignaturePathFor(destinationPath), signature);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The cached image is then not used and is fetched again; the start fetches the
            // pair again when it is needed.
        }
    }

    private async Task<PublishedIntegrity> ResolveIntegrityAsync(LiveImageSourceInfo source, CancellationToken cancellationToken)
    {
        var statementResponse = await FetchSmallAsync(source.StatementUrl, ImageDownloadLimits.MaxStatementBytes, cancellationToken);
        if (statementResponse.Status == HttpStatusCode.NotFound)
        {
            return new PublishedIntegrity(null, SignatureFailedKey, "The ISO release statement is not published.");
        }

        if (!statementResponse.IsSuccess)
        {
            return new PublishedIntegrity(null, DownloadFailedKey, "Could not fetch the ISO release statement.");
        }

        var signatureResponse = await FetchSmallAsync(source.SignatureUrl, ImageDownloadLimits.SignatureFileBytes, cancellationToken);
        if (signatureResponse.Status == HttpStatusCode.NotFound)
        {
            return new PublishedIntegrity(null, SignatureFailedKey, "The ISO release statement's signature is not published.");
        }

        if (!signatureResponse.IsSuccess)
        {
            return new PublishedIntegrity(null, DownloadFailedKey, "Could not fetch the ISO release statement's signature.");
        }

        // An answer over the limit is not a statement or a signature, like any other bytes that
        // do not verify.
        if (statementResponse.Body is not { } statementBytes
            || signatureResponse.Body is not { } signatureFile
            || _signingKey.VerifyStatement(statementBytes, signatureFile) is not { } statement)
        {
            return new PublishedIntegrity(null, SignatureFailedKey, "The ISO release statement is not signed by the release key.");
        }

        return MismatchWithOffer(statement, source.SourceFileName) is { } mismatch
            ? new PublishedIntegrity(null, SignatureFailedKey, mismatch)
            : new PublishedIntegrity(statement, null, null, statementBytes, signatureFile);
    }

    /// <summary>
    /// Why a genuine statement is still not the one for <paramref name="fileName"/>, or null when
    /// it is.
    /// </summary>
    /// <remarks>
    /// The release key signs every release, so a signature alone would let an old statement and
    /// its image be served under a new file name. The statement must name the very file
    /// lastversion.link offered and the version that name carries.
    /// </remarks>
    private static string? MismatchWithOffer(ImageStatement statement, string fileName)
    {
        if (!string.Equals(statement.Name, fileName, StringComparison.Ordinal))
        {
            return $"The signed release statement is of {statement.Name}, not of the offered {fileName}.";
        }

        return ImageVersion.TryParseFromFileName(fileName)?.ToString() is { } version
            && string.Equals(statement.Version, version, StringComparison.Ordinal)
                ? null
                : $"The signed release statement is of version {statement.Version}, not of the version {fileName} names.";
    }

    /// <summary>A cached image of a release whose signature failed is not kept, nor its partial download.</summary>
    private static void DiscardImage(string destinationPath)
    {
        TryDelete(destinationPath);
        TryDelete(PartialPathFor(destinationPath));
        TryDelete(PartialSourcePathFor(destinationPath));
    }

    /// <summary>Size and digests of an image, computed by the launcher itself.</summary>
    internal sealed record ImageDigests(long Size, byte[] Sha256, byte[] Sha512)
    {
        internal string Sha256Hex => Convert.ToHexStringLower(Sha256);
    }

    /// <summary>
    /// The cached image's digests when the pair kept beside it is the release key's, is of this
    /// file and version, and describes it; otherwise null. No pair, no use.
    /// </summary>
    private async Task<ImageDigests?> VerifyCachedImageAsync(
        string destinationPath,
        string fileName,
        IProgress<LiveImagePreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(destinationPath) || ReadKeptStatement(destinationPath, fileName) is not { } statement)
        {
            return null;
        }

        var digests = await ComputeDigestsAsync(destinationPath, progress, StageVerifyCache, cancellationToken);
        return statement.Describes(digests.Size, digests.Sha256, digests.Sha512) ? digests : null;
    }

    /// <summary>The statement kept beside a cached image, if it and its signature still hold.</summary>
    private ImageStatement? ReadKeptStatement(string destinationPath, string fileName)
    {
        var statement = ReadSmallFile(DexTor.SessionHost.SystemImageTrust.HostStatementPathFor(destinationPath), ImageDownloadLimits.MaxStatementBytes);
        var signature = ReadSmallFile(DexTor.SessionHost.SystemImageTrust.HostSignaturePathFor(destinationPath), ImageDownloadLimits.SignatureFileBytes);
        return statement is not null
            && signature is not null
            && _signingKey.VerifyStatement(statement, signature) is { } verified
            && MismatchWithOffer(verified, fileName) is null
                ? verified
                : null;
    }

    private static byte[]? ReadSmallFile(string path, int maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length is > 0 && info.Length <= maxBytes ? File.ReadAllBytes(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The cached image's digests when it is the signed one; otherwise it is deleted and null returned.</summary>
    private async Task<ImageDigests?> TryUseCachedImageAsync(
        string destinationPath,
        string fileName,
        IProgress<LiveImagePreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(destinationPath))
        {
            return null;
        }

        if (await VerifyCachedImageAsync(destinationPath, fileName, progress, cancellationToken) is { } digests)
        {
            return digests;
        }

        TryDelete(destinationPath);
        return null;
    }

    /// <summary>How much of a partial file is fetched again when a download resumes.</summary>
    internal const long ResumeOverlapBytes = 1024 * 1024;

    /// <summary>The partial download of <paramref name="destinationPath"/>.</summary>
    internal static string PartialPathFor(string destinationPath) => destinationPath + ".tmp";

    /// <summary>Where the partial download remembers which server file it belongs to.</summary>
    internal static string PartialSourcePathFor(string destinationPath) => PartialPathFor(destinationPath) + ".source";

    /// <summary>
    /// Downloads the image, continuing a partial file instead of starting over.
    /// </summary>
    /// <remarks>
    /// The partial file survives a cancel, a dropped connection and a killed launcher, and
    /// the next attempt asks the server only for what is missing. The last megabyte is
    /// fetched again, because a process that died mid-write may have left a torn tail.
    /// The request carries <c>If-Range</c> with the validator the partial file was started
    /// with: if the file on the server has changed since, the server sends the whole new
    /// file and the partial one is discarded, so two versions are never spliced.
    /// The whole-file check against the signed statement that follows still decides whether
    /// the result is kept.
    /// </remarks>
    /// <summary>How a download ended: done, failed, or stopped for want of room - with the figures.</summary>
    private sealed record DownloadOutcome(bool Success, IReadOnlyDictionary<string, string>? NoSpace = null, string? Reason = null)
    {
        internal static readonly DownloadOutcome Done = new(true);
        internal static readonly DownloadOutcome Failed = new(false);
    }

    /// <summary>
    /// "Not enough room" in the terms the wizard shows: the drive, what the image needs and what
    /// is free, in bytes. Null when the drive cannot be read or there is enough room.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? CheckSpace(string path, long neededBytes, Func<string, long?>? freeSpace = null)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root) || neededBytes <= 0) return null;
        long? available;
        try
        {
            available = freeSpace is null ? new DriveInfo(root).AvailableFreeSpace : freeSpace(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        // A little headroom: the file system needs some for itself.
        return available is { } free && free < neededBytes + SpaceHeadroomBytes
            ? SpaceArgs(root, neededBytes, free)
            : null;
    }

    private const long SpaceHeadroomBytes = 64L * 1024 * 1024;

    private static Dictionary<string, string> SpaceArgs(string root, long needed, long available) => new()
    {
        ["drive"] = root.TrimEnd('\\'),
        ["needed_bytes"] = needed.ToString(CultureInfo.InvariantCulture),
        ["available_bytes"] = Math.Max(0, available).ToString(CultureInfo.InvariantCulture)
    };

    private static bool IsDiskFull(IOException exception) => (exception.HResult & 0xFFFF) is 112 or 39;

    private async Task<DownloadOutcome> DownloadWithProgressAsync(
        string sourceUrl,
        string destinationPath,
        IProgress<LiveImagePreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var tempPath = PartialPathFor(destinationPath);
        var sourcePath = PartialSourcePathFor(destinationPath);
        try
        {
            EnsureTrusted(sourceUrl);
            var resumeFrom = 0L;
            var validator = ReadPartialValidator(sourcePath, sourceUrl);
            if (File.Exists(tempPath) && validator is not null)
            {
                resumeFrom = Math.Max(0, new FileInfo(tempPath).Length - ResumeOverlapBytes);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, sourceUrl);
            if (resumeFrom > 0)
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(resumeFrom, null);
                request.Headers.TryAddWithoutValidation("If-Range", validator);
                progress?.Report(new LiveImagePreparationProgress(resumeFrom, null, null, null, StageResume));
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // The partial file no longer fits the server's file; start clean next time.
                DiscardPartial(tempPath, sourcePath);
                return DownloadOutcome.Failed;
            }

            if (!response.IsSuccessStatusCode)
            {
                return DownloadOutcome.Failed;
            }

            var resuming = response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange is { From: { } from }
                && from == resumeFrom;
            if (!resuming)
            {
                resumeFrom = 0;
                WritePartialValidator(sourcePath, sourceUrl, ValidatorOf(response));
            }

            long? totalBytes = resuming
                ? response.Content.Headers.ContentRange!.Length
                    ?? (response.Content.Headers.ContentLength is { } rest ? resumeFrom + rest : null)
                : response.Content.Headers.ContentLength;
            if (totalBytes > MaxImageBytes)
            {
                // Not an image: nothing of it is kept, and nothing is written.
                DiscardPartial(tempPath, sourcePath);
                return TooLarge(totalBytes.Value);
            }

            if (totalBytes is { } size && CheckSpace(tempPath, size - resumeFrom) is { } noRoom)
            {
                return new DownloadOutcome(false, noRoom);
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            var started = DateTime.UtcNow;
            var lastProgressAt = started;
            long downloaded = resumeFrom;
            // A resumed download starts where it is, not at zero.
            progress?.Report(new LiveImagePreparationProgress(downloaded, totalBytes, null, null, StageDownload));
            var buffer = new byte[1024 * 64];
            var overLimit = false;
            // The stall timer is armed again before every read: a connection that delivers
            // nothing for StallTimeout is broken off instead of waited on for ever.
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using (var destination = new FileStream(tempPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                destination.SetLength(resumeFrom);
                destination.Position = resumeFrom;
                while (true)
                {
                    stall.CancelAfter(StallTimeout);
                    var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), stall.Token);
                    if (read <= 0)
                    {
                        break;
                    }

                    // A server that sends no length, or more than it announced, is still held
                    // to the ceiling.
                    if (downloaded + read > MaxImageBytes)
                    {
                        overLimit = true;
                        break;
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;

                    var now = DateTime.UtcNow;
                    var isComplete = totalBytes is { } total && downloaded >= total;
                    if (now - lastProgressAt < TimeSpan.FromMilliseconds(100) && !isComplete)
                    {
                        continue;
                    }

                    // Speed is what this session moved, not what an earlier one already had.
                    var elapsed = now - started;
                    var speed = elapsed.TotalSeconds > 0 ? (downloaded - resumeFrom) / elapsed.TotalSeconds : (double?)null;
                    TimeSpan? eta = null;
                    if (totalBytes is { } knownTotal && speed is { } safeSpeed && safeSpeed > 0)
                    {
                        var remaining = Math.Max(knownTotal - downloaded, 0);
                        eta = TimeSpan.FromSeconds(remaining / safeSpeed);
                    }

                    progress?.Report(new LiveImagePreparationProgress(downloaded, totalBytes, speed, eta, StageDownload));
                    lastProgressAt = now;
                }

                stall.CancelAfter(Timeout.InfiniteTimeSpan);
                await destination.FlushAsync(cancellationToken);
            }

            if (overLimit)
            {
                DiscardPartial(tempPath, sourcePath);
                return TooLarge(downloaded);
            }

            if (totalBytes is { } expected && downloaded != expected)
            {
                // The connection ended early. What arrived is kept for the next attempt.
                return DownloadOutcome.Failed;
            }

            TryDelete(destinationPath);
            File.Move(tempPath, destinationPath);
            TryDelete(sourcePath);
            return DownloadOutcome.Done;
        }
        catch (IOException exception) when (IsDiskFull(exception))
        {
            var root = Path.GetPathRoot(Path.GetFullPath(tempPath)) ?? string.Empty;
            long free = 0;
            try { free = new DriveInfo(root).AvailableFreeSpace; } catch (Exception inner) when (inner is IOException or ArgumentException or UnauthorizedAccessException) { }
            return new DownloadOutcome(false, SpaceArgs(root, Math.Max(free + 1, 0), free));
        }
        catch
        {
            // Cancelled, disconnected or failed mid-way: the partial file stays so the
            // next attempt continues from here.
            return DownloadOutcome.Failed;
        }
    }

    private DownloadOutcome TooLarge(long bytes) => new(
        false,
        Reason: string.Format(
            CultureInfo.InvariantCulture,
            "The server offers {0} bytes or more as the image; the launcher accepts at most {1}.",
            bytes,
            MaxImageBytes));

    private static string? ValidatorOf(HttpResponseMessage response) =>
        response.Headers.ETag is { IsWeak: false } etag
            ? etag.Tag
            : response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>The validator a partial file was started with, if it belongs to this URL.</summary>
    private static string? ReadPartialValidator(string sourcePath, string sourceUrl)
    {
        try
        {
            if (!File.Exists(sourcePath)) return null;
            var lines = File.ReadAllLines(sourcePath);
            return lines.Length >= 2
                && string.Equals(lines[0], sourceUrl, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(lines[1])
                    ? lines[1]
                    : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WritePartialValidator(string sourcePath, string sourceUrl, string? validator)
    {
        // Without a validator the server's file cannot be told apart from a newer one, so
        // such a partial file is never resumed.
        if (string.IsNullOrWhiteSpace(validator))
        {
            TryDelete(sourcePath);
            return;
        }

        File.WriteAllLines(sourcePath, [sourceUrl, validator]);
    }

    private static void DiscardPartial(string tempPath, string sourcePath)
    {
        TryDelete(tempPath);
        TryDelete(sourcePath);
    }
    /// <summary>
    /// Reads the image once for its size, SHA-256 and SHA-512, reporting how far it has got.
    /// </summary>
    /// <remarks>
    /// A 2 GB image read with nothing on screen but a sweeping bar looked stuck; the byte
    /// count shows it is moving.
    /// </remarks>
    internal static Task<ImageDigests> ComputeDigestsAsync(
        string filePath,
        IProgress<LiveImagePreparationProgress>? progress,
        string stage,
        CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            var total = stream.Length;
            var buffer = new byte[4 * 1024 * 1024];
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var lastReport = TimeSpan.FromSeconds(-1);
            long processed = 0;
            progress?.Report(new LiveImagePreparationProgress(0, total, null, null, stage));
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha256.AppendData(buffer, 0, read);
                sha512.AppendData(buffer, 0, read);
                processed += read;
                var now = clock.Elapsed;
                if (now - lastReport < TimeSpan.FromMilliseconds(100) && processed < total) continue;
                lastReport = now;
                var speed = now.TotalSeconds > 0 ? processed / now.TotalSeconds : (double?)null;
                TimeSpan? eta = speed is > 0 ? TimeSpan.FromSeconds(Math.Max(0, total - processed) / speed.Value) : null;
                progress?.Report(new LiveImagePreparationProgress(processed, total, speed, eta, stage));
            }

            // The size is what was read, not what the file system reported before the read.
            return new ImageDigests(processed, sha256.GetHashAndReset(), sha512.GetHashAndReset());
        }, cancellationToken);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}
