using System.Net;
using System.Security.Cryptography;
using DexTor.Release;
using DexTor.SessionHost;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The signed release statement for a stick that carries none is fetched from dextoros.com
/// only, and only when the stick holds the current release.
/// </summary>
public sealed class PublishedImageSignatureSourceTests
{
    private const string IndexUrl = "https://dextoros.com/public/lastversion.link";
    private const string CurrentImageUrl = "https://dextoros.com/public/DextorOS_1.1.46.iso";

    private static readonly byte[] CurrentImage = "the current release"u8.ToArray();
    private static readonly byte[] OlderImage = "an older release"u8.ToArray();
    private static readonly SignedStatement Current = TestReleaseKey.Shared.SignImage(CurrentImage, "DextorOS_1.1.46.iso", "1.1.46");

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A site that publishes the current release.</summary>
    private static HttpClient Site(List<Uri> requested, string? index = CurrentImageUrl) =>
        new(new StubHttpHandler(request =>
        {
            var uri = request.RequestUri!;
            requested.Add(uri);
            if (uri.Host != "dextoros.com") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9, 9, 9]) };
            return uri.AbsolutePath switch
            {
                "/public/lastversion.link" when index is not null => Text(index),
                "/public/DextorOS_1.1.46.iso.statement.json" => Bytes(Current.Statement),
                "/public/DextorOS_1.1.46.iso.statement.json.dxsig" => Bytes(Current.SignatureFile),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }));

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    [Fact]
    public async Task TheCurrentReleasesStatementIsFetchedWhenTheStickHoldsTheCurrentRelease()
    {
        var requested = new List<Uri>();
        using var client = Site(requested);

        var result = await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(CurrentImage).ToUpperInvariant(), CancellationToken.None);

        result.Status.Should().Be(PublishedSignatureStatus.Found);
        result.Statement.Should().Equal(Current.Statement);
        result.SignatureFile.Should().Equal(Current.SignatureFile);
        requested.Select(uri => uri.AbsoluteUri).Should().Equal(
            IndexUrl, CurrentImageUrl + ".statement.json", CurrentImageUrl + ".statement.json.dxsig");
    }

    [Fact]
    public async Task AnImageThatIsNotTheCurrentReleaseIsNotPublishedAndNothingElseIsAsked()
    {
        var requested = new List<Uri>();
        using var client = Site(requested);

        var result = await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(OlderImage), CancellationToken.None);

        result.Status.Should().Be(PublishedSignatureStatus.NotPublished);
        result.Statement.Should().BeNull();
        result.SignatureFile.Should().BeNull();
        // The index and the current release's statement, as a download asks them, and no
        // more: there is no address a statement is looked up at by the image's hash, and
        // another image's signature is of no use and is not fetched.
        requested.Select(uri => uri.AbsoluteUri).Should().Equal(IndexUrl, CurrentImageUrl + ".statement.json");
    }

    [Fact]
    public async Task NoSha256FileIsAskedFor()
    {
        var requested = new List<Uri>();
        using var client = Site(requested);

        await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(CurrentImage), CancellationToken.None);

        requested.Should().NotContain(uri => uri.AbsolutePath.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".sig", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheImagesSha256IsNeverPartOfAnAddress()
    {
        var requested = new List<Uri>();
        using var client = Site(requested);

        await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(OlderImage), CancellationToken.None);
        await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(CurrentImage), CancellationToken.None);

        requested.Should().NotBeEmpty();
        requested.Should().NotContain(uri =>
            uri.AbsoluteUri.Contains(Sha256Hex(OlderImage), StringComparison.OrdinalIgnoreCase)
            || uri.AbsoluteUri.Contains(Sha256Hex(CurrentImage), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NoAnswerFromTheSiteIsReportedAsUnreachableNotAsUnknownImage()
    {
        using var offline = new HttpClient(new StubHttpHandler(_ => throw new HttpRequestException("no such host")));
        using var failing = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)));

        (await new PublishedImageSignatureSource(offline).FetchAsync(Sha256Hex(OlderImage), CancellationToken.None))
            .Status.Should().Be(PublishedSignatureStatus.Unreachable);
        (await new PublishedImageSignatureSource(failing).FetchAsync(Sha256Hex(OlderImage), CancellationToken.None))
            .Status.Should().Be(PublishedSignatureStatus.Unreachable);
    }

    [Theory]
    [InlineData("https://example.org/DextorOS_1.1.46.iso")]
    [InlineData("http://dextoros.com/public/DextorOS_1.1.46.iso")]
    [InlineData("https://dextoros.com.example.org/public/DextorOS_1.1.46.iso")]
    public async Task NothingIsFetchedFromAnAddressOutsideDextoros(string imageUrl)
    {
        var requested = new List<Uri>();
        using var client = Site(requested, index: imageUrl);

        var result = await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(CurrentImage), CancellationToken.None);

        result.Status.Should().NotBe(PublishedSignatureStatus.Found);
        requested.Should().OnlyContain(uri => uri.Scheme == "https" && uri.Host == "dextoros.com");
    }

    [Fact]
    public async Task ARedirectAnswerIsNotTakenForASignatureAndNothingElseIsAsked()
    {
        var requested = new List<Uri>();
        using var client = new HttpClient(new StubHttpHandler(request =>
        {
            requested.Add(request.RequestUri!);
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://example.org/elsewhere.dxsig");
            return response;
        }));

        var result = await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(CurrentImage), CancellationToken.None);

        result.Status.Should().Be(PublishedSignatureStatus.Unreachable);
        requested.Should().OnlyContain(uri => uri.Host == "dextoros.com");
    }

    [Fact]
    public async Task AnAnswerTooLargeToBeASignatureIsNotTakenForOne()
    {
        using var client = new HttpClient(new StubHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/public/lastversion.link" => Text(CurrentImageUrl),
            "/public/DextorOS_1.1.46.iso.statement.json" => Bytes(Current.Statement),
            _ => Bytes(new byte[64 * 1024])
        }));

        var result = await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(CurrentImage), CancellationToken.None);

        result.Status.Should().Be(PublishedSignatureStatus.NotPublished);
        result.SignatureFile.Should().BeNull();
    }

    [Fact]
    public async Task AnAnswerThatIsNotAStatementIsNotTakenForOne()
    {
        using var client = new HttpClient(new StubHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/public/lastversion.link" => Text(CurrentImageUrl),
            "/public/DextorOS_1.1.46.iso.statement.json" => Text(Sha256Hex(CurrentImage) + "  DextorOS_1.1.46.iso"),
            _ => Bytes(Current.SignatureFile)
        }));

        var result = await new PublishedImageSignatureSource(client).FetchAsync(Sha256Hex(CurrentImage), CancellationToken.None);

        result.Status.Should().Be(PublishedSignatureStatus.NotPublished);
    }

    [Fact]
    public async Task SomethingThatIsNotASha256IsNeverSent()
    {
        var requested = new List<Uri>();
        using var client = Site(requested);

        var result = await new PublishedImageSignatureSource(client).FetchAsync("../../etc/passwd", CancellationToken.None);

        result.Status.Should().Be(PublishedSignatureStatus.NotPublished);
        requested.Should().BeEmpty();
    }

    [Fact]
    public async Task ADownloadKeepsTheSignedStatementBesideTheImageForTheStickAndLaterStarts()
    {
        var cacheRoot = Path.Combine(Path.GetTempPath(), "DexTorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cacheRoot);
        try
        {
            var key = new TestReleaseKey();
            var signed = key.SignImage(CurrentImage, "DextorOS_1.1.46.iso", "1.1.46");
            using var client = new HttpClient(new StubHttpHandler(request => request.RequestUri!.AbsolutePath switch
            {
                "/public/lastversion.link" => Text(CurrentImageUrl),
                "/public/DextorOS_1.1.46.iso.statement.json" => Bytes(signed.Statement),
                "/public/DextorOS_1.1.46.iso.statement.json.dxsig" => Bytes(signed.SignatureFile),
                _ => Bytes(CurrentImage)
            }));

            var result = await new LiveImagePreparationService(client, key.Public, new ImageVersionLedger(Path.Combine(cacheRoot, "ledger", ImageVersionLedger.LedgerFileName))).PrepareFromIndexAsync(cacheRoot);

            result.Success.Should().BeTrue(result.ErrorMessage);
            var statement = SystemImageTrust.HostStatementPathFor(result.LocalImagePath!);
            var signature = SystemImageTrust.HostSignaturePathFor(result.LocalImagePath!);
            statement.Should().Be(Path.Combine(cacheRoot, "DextorOS_1.1.46.iso.statement.json"));
            signature.Should().Be(Path.Combine(cacheRoot, "DextorOS_1.1.46.iso.statement.json.dxsig"));
            File.ReadAllBytes(statement).Should().Equal(signed.Statement);
            File.ReadAllBytes(signature).Should().Equal(signed.SignatureFile);

            // They outlive the image they belong to: a stick still holding that image needs them.
            TemporaryCacheCleaner.RemoveOtherImages(cacheRoot, "DextorOS_1.1.47.iso");
            File.Exists(result.LocalImagePath).Should().BeFalse();
            File.Exists(statement).Should().BeTrue();
            File.Exists(signature).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(cacheRoot, recursive: true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
