using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

using DexTor.Release;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

public sealed class LiveImagePreparationServiceTests
{
    /// <summary>A release key made for the tests; the real private key is never in this repository.</summary>
    private static readonly TestReleaseKey TestPrivateKeyOwner = new("DexTor OS Test");

    private static readonly ImageSigningKey TestKey = TestPrivateKeyOwner.Public;

    private const string ImageName = "DextorOS_1_1_45.iso";

    /// <summary>The statement and <c>.dxsig</c> the release process publishes for <paramref name="image"/>.</summary>
    private static SignedStatement Sign(byte[] image, TestReleaseKey? key = null) =>
        (key ?? TestPrivateKeyOwner).SignImage(image, ImageName, "1.1.45");

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A service that remembers verified versions in a file of its own, so tests do not share a floor.</summary>
    private static LiveImagePreparationService NewService(HttpClient client) => new(
        client,
        TestKey,
        new ImageVersionLedger(Path.Combine(Path.GetTempPath(), "dextor_live_image_tests", $"{Path.GetRandomFileName()}.json")));

    [Fact]
    public async Task OnePassProducesSizeSha256AndSha512AndReportsBytesChecked()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var bytes = new byte[9 * 1024 * 1024 + 17];
            new Random(7).NextBytes(bytes);
            var path = Path.Combine(cacheRoot, "image.iso");
            await File.WriteAllBytesAsync(path, bytes);
            var reports = new List<LiveImagePreparationProgress>();
            var progress = new SynchronousProgress<LiveImagePreparationProgress>(reports.Add);

            var digests = await LiveImagePreparationService.ComputeDigestsAsync(
                path, progress, LiveImagePreparationService.StageVerifySha256, CancellationToken.None);

            digests.Size.Should().Be(bytes.Length);
            digests.Sha256.Should().Equal(SHA256.HashData(bytes));
            digests.Sha512.Should().Equal(SHA512.HashData(bytes));
            digests.Sha256Hex.Should().Be(Sha256Hex(bytes));
            reports.Should().NotBeEmpty();
            reports.Should().OnlyContain(report => report.TotalBytes == bytes.Length
                && report.Stage == LiveImagePreparationService.StageVerifySha256);
            reports[^1].BytesDownloaded.Should().Be(bytes.Length);
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public void TheStatementAndItsSignatureAreLookedForNextToTheImage()
    {
        var info = LiveImagePreparationService.ParseSourceInfo("https://dextoros.com/public/1.1.45/DextorOS_1_1_45.iso\n");

        info!.StatementUrl.Should().Be("https://dextoros.com/public/1.1.45/DextorOS_1_1_45.iso.statement.json");
        info.SignatureUrl.Should().Be("https://dextoros.com/public/1.1.45/DextorOS_1_1_45.iso.statement.json.dxsig");
        info.SourceFileName.Should().Be("DextorOS_1_1_45.iso");
    }

    private const string ImageUrl = "https://dextoros.com/public/DextorOS_1_1_45.iso";
    private const string ImageTag = "\"image-v1\"";

    /// <summary>A server for one signed image that honours Range and If-Range like Cloudflare does.</summary>
    private static HttpClient ImageServer(byte[] image, string etag, List<HttpRequestMessage> requests, int? failAfterBytes = null)
    {
        var signed = Sign(image);
        return new HttpClient(new StubHttpHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("lastversion.link", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ImageUrl) };
            }

            if (path.EndsWith(ImageSigningKey.StatementSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(signed.Statement) };
            }

            if (path.EndsWith(ImageSigningKey.SignatureSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(signed.SignatureFile) };
            }

            requests.Add(request);
            var ifRange = request.Headers.TryGetValues("If-Range", out var values) ? values.Single() : null;
            var from = request.Headers.Range?.Ranges.Single().From;
            var body = from is { } start && ifRange == etag ? image[(int)start..] : image;
            Stream stream = new MemoryStream(body);
            if (failAfterBytes is { } limit) stream = new FailingStream(body, limit);
            var response = new HttpResponseMessage(body.Length == image.Length ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(stream)
            };
            response.Content.Headers.ContentLength = body.Length;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from!.Value, image.Length - 1, image.Length);
            }
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
            return response;
        }));
    }

    private sealed class FailingStream(byte[] data, int limit) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= limit) throw new IOException("The connection was reset.");
            return base.Read(buffer, offset, (int)Math.Min(count, limit - Position));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= limit) throw new IOException("The connection was reset.");
            return base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, limit - Position)], cancellationToken);
        }
    }

    private static byte[] RandomImage(int length)
    {
        var bytes = new byte[length];
        new Random(11).NextBytes(bytes);
        return bytes;
    }

    [Fact]
    public async Task ADroppedConnectionKeepsWhatArrivedForTheNextAttempt()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var image = RandomImage(3 * 1024 * 1024);
            var requests = new List<HttpRequestMessage>();
            using var client = ImageServer(image, ImageTag, requests, failAfterBytes: 2 * 1024 * 1024 + 5);

            var result = await NewService(client).PrepareFromIndexAsync(cacheRoot);

            result.Success.Should().BeFalse();
            var partial = Path.Combine(cacheRoot, "DextorOS_1_1_45.iso.tmp");
            File.Exists(partial).Should().BeTrue();
            new FileInfo(partial).Length.Should().Be(2 * 1024 * 1024 + 5);
            File.ReadAllLines(partial + ".source").Should().Equal(ImageUrl, ImageTag);
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task ThePartialImageIsContinuedFromWhereItStoppedWithTheLastMegabyteFetchedAgain()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var image = RandomImage(3 * 1024 * 1024);
            var partialLength = 2 * 1024 * 1024 + 5;
            await File.WriteAllBytesAsync(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso.tmp"), image[..partialLength]);
            await File.WriteAllLinesAsync(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso.tmp.source"), [ImageUrl, ImageTag]);
            var requests = new List<HttpRequestMessage>();
            using var client = ImageServer(image, ImageTag, requests);
            var reports = new List<LiveImagePreparationProgress>();

            var result = await NewService(client).PrepareFromIndexAsync(
                cacheRoot, new SynchronousProgress<LiveImagePreparationProgress>(reports.Add));

            result.Success.Should().BeTrue(result.ErrorMessage);
            File.ReadAllBytes(result.LocalImagePath!).Should().Equal(image);
            requests.Should().ContainSingle();
            requests[0].Headers.Range!.Ranges.Single().From.Should().Be(partialLength - LiveImagePreparationService.ResumeOverlapBytes);
            requests[0].Headers.GetValues("If-Range").Should().Equal(ImageTag);
            reports.Should().Contain(report => report.Stage == LiveImagePreparationService.StageResume);
            reports.Where(report => report.Stage == LiveImagePreparationService.StageDownload && report.TotalBytes is not null)
                .Should().OnlyContain(report => report.TotalBytes == image.Length && report.BytesDownloaded >= partialLength - LiveImagePreparationService.ResumeOverlapBytes);
            File.Exists(result.LocalImagePath + ".tmp").Should().BeFalse();
            File.Exists(result.LocalImagePath + ".tmp.source").Should().BeFalse();
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task APartialFileOfAnImageThatChangedOnTheServerIsNeverSplicedIn()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var oldImage = RandomImage(3 * 1024 * 1024);
            var newImage = oldImage.Select(value => (byte)(value ^ 0x5a)).ToArray();
            await File.WriteAllBytesAsync(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso.tmp"), oldImage[..(2 * 1024 * 1024)]);
            await File.WriteAllLinesAsync(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso.tmp.source"), [ImageUrl, ImageTag]);
            var requests = new List<HttpRequestMessage>();
            using var client = ImageServer(newImage, "\"image-v2\"", requests);

            var result = await NewService(client).PrepareFromIndexAsync(cacheRoot);

            result.Success.Should().BeTrue(result.ErrorMessage);
            File.ReadAllBytes(result.LocalImagePath!).Should().Equal(newImage, "the server sent the whole new file");
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public async Task InspectionRecognizesTheCachedImageTheReleaseKeySigned()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("verified DexTor image");
            await File.WriteAllBytesAsync(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso"), bytes);
            using var client = CreateClient(Sign(bytes));
            var service = NewService(client);

            var result = await service.InspectCacheFromIndexAsync(cacheRoot);

            result.Success.Should().BeTrue();
            result.IsReady.Should().BeTrue();
            result.LocalImagePath.Should().Be(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso"));
            result.SourceSha256.Should().Be(Sha256Hex(bytes));
            result.SourceSizeBytes.Should().Be(bytes.Length);
            result.SigningKey.Should().Be("DexTor OS Test · " + TestKey.ShortFingerprint);
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task InspectionRequestsDownloadWhenCurrentImageIsMissingOrInvalid()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso"), "outdated image");
            var current = Encoding.UTF8.GetBytes("current image");
            using var client = CreateClient(Sign(current));
            var service = NewService(client);

            var result = await service.InspectCacheFromIndexAsync(cacheRoot);

            result.Success.Should().BeTrue();
            result.IsReady.Should().BeFalse();
            result.SourceUrl.Should().Be("https://dextoros.com/public/DextorOS_1_1_45.iso");
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task ACachedImageWhoseSignatureFailsIsDeletedAndReportedAsSuch()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("image signed by someone else");
            var cached = Path.Combine(cacheRoot, "DextorOS_1_1_45.iso");
            await File.WriteAllBytesAsync(cached, bytes);
            var stranger = new TestReleaseKey("Stranger");
            using var client = CreateClient(Sign(bytes, stranger));

            var result = await NewService(client).InspectCacheFromIndexAsync(cacheRoot);

            result.Success.Should().BeFalse();
            result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
            File.Exists(cached).Should().BeFalse("a file the release key did not sign is not kept");
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task NothingIsDownloadedWhenTheSignatureIsMissing()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var image = Encoding.UTF8.GetBytes("unsigned image");
            var signed = Sign(image);
            var imageRequests = 0;
            using var client = new HttpClient(new StubHttpHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("lastversion.link", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ImageUrl) };
                if (path.EndsWith(ImageSigningKey.StatementSuffix, StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(signed.Statement) };
                if (path.EndsWith(ImageSigningKey.SignatureSuffix, StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                imageRequests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) };
            }));

            var result = await NewService(client).PrepareFromIndexAsync(cacheRoot);

            result.Success.Should().BeFalse();
            result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
            imageRequests.Should().Be(0, "a release without a valid signature is not worth the download");
            Directory.EnumerateFiles(cacheRoot).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task AnImageThatTheSignedStatementDoesNotDescribeIsDeleted()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var signed = Encoding.UTF8.GetBytes("the image the release key signed");
            var served = Encoding.UTF8.GetBytes("a different image on the wire");
            using var client = CreateClient(Sign(signed), served);

            var result = await NewService(client).PrepareFromIndexAsync(cacheRoot);

            result.Success.Should().BeFalse();
            result.ErrorMessageKey.Should().Be(LiveImagePreparationService.ChecksumFailedKey);
            File.Exists(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task AnImageWhoseNameStatesNoVersionIsRefused()
    {
        // The statement's version must be the one the offered name carries; a name that
        // carries none can match no statement.
        var cacheRoot = CreateTempDirectory();
        try
        {
            var image = Encoding.UTF8.GetBytes("an image");
            var signed = TestPrivateKeyOwner.SignImage(image, "latest.iso", "1.1.45");
            var requested = new List<Uri>();
            using var client = new HttpClient(new StubHttpHandler(request =>
            {
                requested.Add(request.RequestUri!);
                var path = request.RequestUri!.AbsolutePath;
                HttpContent content = path.EndsWith("lastversion.link", StringComparison.OrdinalIgnoreCase)
                    ? new StringContent("https://dextoros.com/public/latest.iso")
                    : path.EndsWith(ImageSigningKey.StatementSuffix, StringComparison.OrdinalIgnoreCase)
                        ? new ByteArrayContent(signed.Statement)
                        : path.EndsWith(ImageSigningKey.SignatureSuffix, StringComparison.OrdinalIgnoreCase)
                            ? new ByteArrayContent(signed.SignatureFile)
                            : new ByteArrayContent(image);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));

            var result = await NewService(client).PrepareFromIndexAsync(cacheRoot);

            result.Success.Should().BeFalse();
            result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
            requested.Should().NotContain(new Uri("https://dextoros.com/public/latest.iso"));
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task InspectionFailsWhenTempCacheCannotBeCreatedAsDirectory()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            var current = Encoding.UTF8.GetBytes("current image");
            using var client = CreateClient(Sign(current));
            var service = NewService(client);

            var result = await service.InspectCacheFromIndexAsync(tempFile);

            result.Success.Should().BeFalse();
            result.IsReady.Should().BeFalse();
            result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task DownloadClosesTemporaryFileBeforePromotingItToCachedIso()
    {
        var cacheRoot = CreateTempDirectory();
        var imageBytes = Encoding.UTF8.GetBytes("downloaded DexTor image");
        try
        {
            using var client = CreateClient(Sign(imageBytes), imageBytes);
            var service = NewService(client);

            var result = await service.PrepareFromIndexAsync(cacheRoot);

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.LocalImagePath.Should().Be(Path.Combine(cacheRoot, "DextorOS_1_1_45.iso"));
            result.SigningKey.Should().Contain(TestKey.ShortFingerprint);
            File.ReadAllBytes(result.LocalImagePath!).Should().Equal(imageBytes);
            File.Exists(result.LocalImagePath + ".tmp").Should().BeFalse();
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    private static HttpClient CreateClient(SignedStatement signed, byte[]? image = null)
    {
        return new HttpClient(new StubHttpHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpContent content = path.EndsWith(ImageSigningKey.StatementSuffix, StringComparison.OrdinalIgnoreCase)
                ? new ByteArrayContent(signed.Statement)
                : path.EndsWith(ImageSigningKey.SignatureSuffix, StringComparison.OrdinalIgnoreCase)
                    ? new ByteArrayContent(signed.SignatureFile)
                    : path.EndsWith("lastversion.link", StringComparison.OrdinalIgnoreCase) || image is null
                        ? new StringContent(ImageUrl)
                        : new ByteArrayContent(image);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "DexTorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(handler(request));
        }
    }

    /// <summary>A release index naming <paramref name="imageUrl"/>; every request is recorded, and only the index answers.</summary>
    private static HttpClient IndexNaming(string imageUrl, List<Uri> requested) => new(new StubHttpHandler(request =>
    {
        requested.Add(request.RequestUri!);
        return request.RequestUri!.AbsolutePath.EndsWith("lastversion.link", StringComparison.OrdinalIgnoreCase)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(imageUrl + "\n") }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }));

    [Theory]
    [InlineData("https://mirror.example.com/DextorOS_1_1_49.iso")]
    [InlineData("http://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso")]
    [InlineData("https://dextoros.com.example.com/DextorOS_1_1_49.iso")]
    [InlineData("https://github.com/dextoros/dextor-os/releases/download/v1.1.49/DextorOS_1_1_49.iso")]
    public async Task NothingIsDownloadedFromAnAddressOutsideDextoros(string imageUrl)
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var requested = new List<Uri>();
            using var client = IndexNaming(imageUrl, requested);
            var service = NewService(client);

            var inspection = await service.InspectCacheFromIndexAsync(cacheRoot);
            var preparation = await service.PrepareFromIndexAsync(cacheRoot);

            inspection.Success.Should().BeFalse();
            inspection.ErrorMessageKey.Should().Be(LiveImagePreparationService.UntrustedSourceKey);
            inspection.SourceUrl.Should().Be(imageUrl);
            preparation.Success.Should().BeFalse();
            preparation.ErrorMessageKey.Should().Be(LiveImagePreparationService.UntrustedSourceKey);
            preparation.ErrorMessage.Should().Contain(imageUrl);
            requested.Should().OnlyContain(uri => uri.AbsoluteUri == LiveImagePreparationService.LiveImageSourceIndexUrl,
                "neither the image nor its statement or signature is asked for");
            Directory.EnumerateFiles(cacheRoot).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

    [Fact]
    public async Task AnImageOnDextorosGoesOnToItsSignature()
    {
        var cacheRoot = CreateTempDirectory();
        try
        {
            var requested = new List<Uri>();
            using var client = IndexNaming("https://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso", requested);
            var service = NewService(client);

            var result = await service.InspectCacheFromIndexAsync(cacheRoot);

            result.ErrorMessageKey.Should().NotBe(LiveImagePreparationService.UntrustedSourceKey);
            requested.Should().Contain(new Uri("https://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso.statement.json"));
        }
        finally
        {
            Directory.Delete(cacheRoot, true);
        }
    }

}

/// <summary>
/// The key's check of a release statement as the launcher uses it. The DXSIG1 algorithm itself
/// is held to the published vectors in <see cref="Dxsig1Tests"/>.
/// </summary>
public sealed class ImageSigningKeyTests
{
    private static readonly TestReleaseKey PrivateKeyOwner = new("Test");
    private static readonly ImageSigningKey Key = PrivateKeyOwner.Public;
    private static readonly SignedStatement Signed = PrivateKeyOwner.SignImage("DexTor OS image"u8.ToArray());

    [Fact]
    public void ASignedStatementIsReturnedAsItSays()
    {
        var statement = Key.VerifyStatement(Signed.Statement, Signed.SignatureFile);

        statement.Should().Be(Signed.Content);
        statement!.Describes(Signed.Content.Size, SHA256.HashData("DexTor OS image"u8), SHA512.HashData("DexTor OS image"u8)).Should().BeTrue();
    }

    [Fact]
    public void AnotherStatementAnotherKeyOrAnotherDomainIsRejected()
    {
        var other = PrivateKeyOwner.SignImage("another image"u8.ToArray());
        var stranger = new TestReleaseKey("Stranger").SignImage("DexTor OS image"u8.ToArray());
        var otherDomain = ImageSigningKey.EncodeSignatureFile(PrivateKeyOwner.SignBytes(Signed.Statement, "dextor/other/v1"));

        Key.VerifyStatement(other.Statement, Signed.SignatureFile).Should().BeNull();
        Key.VerifyStatement(Signed.Statement, stranger.SignatureFile).Should().BeNull();
        Key.VerifyStatement(Signed.Statement, otherDomain).Should().BeNull();
    }

    [Fact]
    public void ASignatureFileInAnyOtherFormThanThePublishedOneIsRejected()
    {
        var text = Encoding.ASCII.GetString(Signed.SignatureFile);
        var raw = Convert.FromBase64String(text.TrimEnd('\n'));

        Signed.SignatureFile.Length.Should().Be(ImageSigningKey.SignatureFileBytes);
        Key.VerifyStatement(Signed.Statement, raw).Should().BeNull("the raw signature is not the published file");
        Key.VerifyStatement(Signed.Statement, Encoding.ASCII.GetBytes(text.TrimEnd('\n'))).Should().BeNull("no line feed");
        Key.VerifyStatement(Signed.Statement, Encoding.ASCII.GetBytes(text.TrimEnd('\n') + "\r\n")).Should().BeNull("CR LF");
        Key.VerifyStatement(Signed.Statement, Encoding.ASCII.GetBytes(text + "\n")).Should().BeNull("two line feeds");
        Key.VerifyStatement(Signed.Statement, []).Should().BeNull();
    }

    [Fact]
    public void TheReleaseKeyIsBuiltInWithItsFingerprint()
    {
        ImageSigningKey.Release.Name.Should().Be("DexTor OS Release");
        ImageSigningKey.Release.ShortFingerprint.Should().Be("2A91 41FA D749 F41F F543 0A24 192B 4235 2694 B598");
        using var client = new HttpClient();
        new LiveImagePreparationService(client, versionLedger: new ImageVersionLedger(Path.Combine(Path.GetTempPath(), "dextor_live_image_tests", $"{Path.GetRandomFileName()}.json")))
            .SigningKeyDescription.Should().Be("DexTor OS Release · 2A91 41FA D749 F41F F543 0A24 192B 4235 2694 B598");
    }
}
