using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DexTor.Contracts;

namespace DexTor.Release;

public sealed record ReleaseDownloadResult(
    bool Success,
    string FilePath,
    string? ErrorMessage = null,
    bool FromCache = false);

public interface IReleaseDownloader
{
    Task<ReleaseDownloadResult> DownloadAsync(
        string source,
        string destinationPath,
        string expectedSha256,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Puts the release image into the release cache and keeps it only when it hashes to the
/// expected SHA-256.
/// </summary>
/// <remarks>
/// <para>
/// The image comes from one of two places. The usual one is a file on a local drive: the wizard
/// has already downloaded and verified the image and hands its path over. The other is
/// https://dextoros.com (<see cref="ImageSourcePolicy"/>). Nothing else is read: no
/// <c>file:</c> address, no network share, no device path, no other host and no http.
/// </para>
/// <para>
/// The image is about 2 GB, so it is never held in memory: it is copied in pieces, hashed as it
/// passes, and cut off at <see cref="ImageDownloadLimits.MaxImageBytes"/>.
/// </para>
/// </remarks>
public sealed class ReleaseDownloader : IReleaseDownloader
{
    private const int BufferBytes = 1024 * 1024;

    private readonly HttpClient _httpClient;

    public ReleaseDownloader(HttpClient? httpClient = null)
    {
        // No redirect is followed: one could lead away from dextoros.com.
        _httpClient = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = ImageDownloadLimits.ConnectTimeout
        });
    }

    /// <summary>The ceiling on the image's size; lowered by tests only.</summary>
    internal long MaxImageBytes { get; init; } = ImageDownloadLimits.MaxImageBytes;

    /// <summary>How long the download may stand still; shortened by tests only.</summary>
    internal TimeSpan StallTimeout { get; init; } = ImageDownloadLimits.StallTimeout;

    public async Task<ReleaseDownloadResult> DownloadAsync(
        string source,
        string destinationPath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return new ReleaseDownloadResult(false, destinationPath, "Source is required.");
        }

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return new ReleaseDownloadResult(false, destinationPath, "Expected SHA-256 hash is required.");
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return new ReleaseDownloadResult(false, destinationPath, "Destination path is required.");
        }

        var kind = Classify(source);
        if (kind == SourceKind.Refused)
        {
            return new ReleaseDownloadResult(
                false,
                destinationPath,
                $"The release source must be a file on a local drive or an https://{ImageSourcePolicy.TrustedHost} address.");
        }

        var expected = NormalizeHex(expectedSha256);
        try
        {
            var destinationDirectory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(destinationDirectory))
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            if (File.Exists(destinationPath)
                && string.Equals(await HashFileAsync(destinationPath, cancellationToken), expected, StringComparison.Ordinal))
            {
                return new ReleaseDownloadResult(true, destinationPath, FromCache: true);
            }

            var tempPath = destinationPath + ".tmp";
            try
            {
                var actual = kind == SourceKind.LocalFile
                    ? await CopyLocalAsync(Path.GetFullPath(source), tempPath, cancellationToken)
                    : await DownloadFromHttpAsync(source, tempPath, cancellationToken);

                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    return new ReleaseDownloadResult(
                        false,
                        destinationPath,
                        "SHA-256 verification failed.");
                }

                File.Move(tempPath, destinationPath, overwrite: true);
                return new ReleaseDownloadResult(true, destinationPath);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
        catch (Exception exception)
        {
            return new ReleaseDownloadResult(false, destinationPath, exception.Message);
        }
    }

    internal enum SourceKind
    {
        Refused,
        LocalFile,
        TrustedHttps
    }

    /// <summary>Where <paramref name="source"/> points, or that this downloader does not read it.</summary>
    internal static SourceKind Classify(string source)
    {
        if (IsLocalDrivePath(source))
        {
            return SourceKind.LocalFile;
        }

        // Anything with a scheme - file:, http:, ftp: - except https://dextoros.com; a share
        // (\\server\share), a device path (\\?\, \\.\) and a relative path are not parsed as
        // a trusted address either.
        return Uri.TryCreate(source, UriKind.Absolute, out var uri) && ImageSourcePolicy.IsTrusted(uri)
            ? SourceKind.TrustedHttps
            : SourceKind.Refused;
    }

    /// <summary><c>C:\folder\image.iso</c>: a full path on a lettered drive and nothing more exotic.</summary>
    public static bool IsLocalDrivePath(string? path) =>
        path is { Length: >= 4 }
        && char.IsAsciiLetter(path[0])
        && path[1] == ':'
        && path[2] is '\\' or '/'
        // The drive's colon is the only one: no alternate data stream, no second drive.
        && path.IndexOf(':', 2) < 0
        && path.IndexOfAny(Path.GetInvalidPathChars()) < 0;

    private async Task<string> CopyLocalAsync(string sourcePath, string tempPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Release source file was not found.", sourcePath);
        }

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length > MaxImageBytes)
        {
            throw TooLarge(source.Length);
        }

        return await CopyAndHashAsync(source, tempPath, stallTimeout: null, cancellationToken);
    }

    private async Task<string> DownloadFromHttpAsync(string url, string tempPath, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to download release from {url}.");
        }

        if (response.Content.Headers.ContentLength is { } announced && announced > MaxImageBytes)
        {
            throw TooLarge(announced);
        }

        await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await CopyAndHashAsync(sourceStream, tempPath, StallTimeout, cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="source"/> to <paramref name="tempPath"/> piece by piece and returns
    /// the SHA-256 of what was written, in upper-case hex.
    /// </summary>
    private async Task<string> CopyAndHashAsync(
        Stream source,
        string tempPath,
        TimeSpan? stallTimeout,
        CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var buffer = new byte[BufferBytes];
        long written = 0;
        await using (var target = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            BufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            while (true)
            {
                int read;
                try
                {
                    // Armed again before every read: a source that delivers nothing for the
                    // whole timeout is given up on.
                    if (stallTimeout is { } limit) stall.CancelAfter(limit);
                    read = await source.ReadAsync(buffer, stall.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("The release download stopped delivering data.");
                }

                if (read <= 0)
                {
                    break;
                }

                // A source that announced no length, or more than it announced, is still held
                // to the ceiling.
                if (written + read > MaxImageBytes)
                {
                    throw TooLarge(written + read);
                }

                sha256.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                written += read;
            }

            stall.CancelAfter(Timeout.InfiniteTimeSpan);
            await target.FlushAsync(cancellationToken);
        }

        return Convert.ToHexString(sha256.GetHashAndReset());
    }

    /// <summary>The SHA-256 of a file in upper-case hex, read in pieces; null when it is over the ceiling.</summary>
    private async Task<string?> HashFileAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxImageBytes)
        {
            return null;
        }

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferBytes];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            sha256.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(sha256.GetHashAndReset());
    }

    private InvalidDataException TooLarge(long bytes) => new(string.Format(
        CultureInfo.InvariantCulture,
        "The release source is {0} bytes or more; at most {1} are accepted.",
        bytes,
        MaxImageBytes));

    private static string NormalizeHex(string value)
    {
        return (value ?? string.Empty).Replace(" ", string.Empty, StringComparison.InvariantCulture)
            .ToUpperInvariant();
    }
}
