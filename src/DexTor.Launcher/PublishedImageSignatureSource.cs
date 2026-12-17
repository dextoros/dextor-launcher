using System.Net;
using System.Net.Http;
using DexTor.Contracts;
using DexTor.Release;
using DexTor.SessionHost;

namespace DexTor.Launcher;

/// <summary>
/// Fetches the current release's signed statement from dextoros.com, for a stick that holds
/// the current release and lost its <c>system.img.statement.json</c> or its <c>.dxsig</c>.
/// </summary>
/// <remarks>
/// Creation puts the pair on the stick, and a download keeps it in this computer's cache.
/// This is the third place: when neither has it (the files were deleted from the stick, on a
/// computer that never downloaded the image), the current release named by
/// <c>lastversion.link</c> is asked, and its statement and <c>.dxsig</c> are handed back only
/// when the statement's SHA-256 is the stick's. Nothing is believed here: the start checks
/// the signature with the release key and the statement against the whole image like any
/// other pair - the site is only where it comes from.
/// <para>
/// Only dextoros.com is asked (<see cref="ImageSourcePolicy"/>), no redirect is followed, and
/// nothing about the stick or the computer is sent: the three requests are the ones a
/// download makes. An image that is not the current release has no statement here; such a
/// stick, like one made by a launcher from before the check, is created again.
/// </para>
/// </remarks>
internal sealed class PublishedImageSignatureSource : ISystemImageSignatureSource
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private readonly HttpClient _httpClient;
    private readonly string _indexUrl;

    internal PublishedImageSignatureSource(HttpClient? httpClient = null, string? indexUrl = null)
    {
        // No redirect is followed: one could lead away from dextoros.com.
        _httpClient = httpClient ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        _indexUrl = indexUrl ?? LiveImagePreparationService.LiveImageSourceIndexUrl;
    }

    public async Task<PublishedSignature> FetchAsync(string sha256Hex, CancellationToken cancellationToken)
    {
        if (sha256Hex is not { Length: 64 } || !sha256Hex.All(Uri.IsHexDigit))
        {
            return new PublishedSignature(PublishedSignatureStatus.NotPublished);
        }

        return await FromCurrentReleaseAsync(sha256Hex.ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<PublishedSignature> FromCurrentReleaseAsync(string sha256, CancellationToken cancellationToken)
    {
        var (indexStatus, index) = await GetAsync(_indexUrl, ImageDownloadLimits.MaxIndexBytes, cancellationToken).ConfigureAwait(false);
        if (indexStatus != PublishedSignatureStatus.Found) return new PublishedSignature(indexStatus);
        if (LiveImagePreparationService.ParseSourceInfo(System.Text.Encoding.UTF8.GetString(index!)) is not { } source
            || !ImageSourcePolicy.IsTrusted(new Uri(source.SourceUrl)))
        {
            return new PublishedSignature(PublishedSignatureStatus.NotPublished);
        }

        var (statementStatus, statement) = await GetAsync(source.StatementUrl, ImageDownloadLimits.MaxStatementBytes, cancellationToken).ConfigureAwait(false);
        if (statementStatus != PublishedSignatureStatus.Found) return new PublishedSignature(statementStatus);
        // Read, not trusted: only to tell whether this release is the stick's image at all.
        if (ImageStatement.Parse(statement) is not { } content || !string.Equals(content.Sha256, sha256, StringComparison.Ordinal))
        {
            return new PublishedSignature(PublishedSignatureStatus.NotPublished);
        }

        var (signatureStatus, signature) = await GetAsync(source.SignatureUrl, ImageDownloadLimits.SignatureFileBytes, cancellationToken).ConfigureAwait(false);
        return signatureStatus == PublishedSignatureStatus.Found
            ? new PublishedSignature(PublishedSignatureStatus.Found, statement, signature)
            : new PublishedSignature(signatureStatus);
    }

    /// <summary>One small file from dextoros.com: its bytes, that it is not there, or no answer.</summary>
    private async Task<(PublishedSignatureStatus Status, byte[]? Bytes)> GetAsync(string url, int maxBytes, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !ImageSourcePolicy.IsTrusted(uri))
        {
            return (PublishedSignatureStatus.NotPublished, null);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                return (PublishedSignatureStatus.NotPublished, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (PublishedSignatureStatus.Unreachable, null);
            }

            if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
            {
                return (PublishedSignatureStatus.NotPublished, null);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[maxBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length
                && (read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            return total is 0 || total > maxBytes
                ? (PublishedSignatureStatus.NotPublished, null)
                : (PublishedSignatureStatus.Found, buffer[..total]);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (PublishedSignatureStatus.Unreachable, null);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return (PublishedSignatureStatus.Unreachable, null);
        }
    }
}
