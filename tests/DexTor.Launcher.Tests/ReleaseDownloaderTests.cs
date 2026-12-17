using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

using FluentAssertions;

using DexTor.Release;

using Xunit;

namespace DexTor.Launcher.Tests;

public sealed class ReleaseDownloaderTests
{
    [Fact]
    public async Task DownloadAsyncDeletesTempFileOnMissingLocalSource()
    {
        var root = Path.Combine(Path.GetTempPath(), "dextor_release_downloader_tests", Path.GetRandomFileName());
        var source = Path.Combine(root, "missing_system.img");
        var destination = Path.Combine(root, "cache", "system.img");
        var destinationTemp = destination + ".tmp";

        try
        {
            var downloader = new ReleaseDownloader();
            var result = await downloader.DownloadAsync(
                source,
                destination,
                new string('a', 64));

            result.Success.Should().BeFalse();
            File.Exists(destinationTemp).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task DownloadAsyncDeletesTempFileOnHashMismatch()
    {
        var root = Path.Combine(Path.GetTempPath(), "dextor_release_downloader_tests", Path.GetRandomFileName());
        var source = Path.Combine(root, "system.img");
        var destination = Path.Combine(root, "cache", "system.img");
        var destinationTemp = destination + ".tmp";

        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(source, "dextor-release-payload");

            var downloader = new ReleaseDownloader();
            var result = await downloader.DownloadAsync(
                source,
                destination,
                new string('f', 64));

            result.Success.Should().BeFalse();
            File.Exists(destinationTemp).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task AFileAddressIsRefusedEvenWhenTheFileExists()
    {
        var root = Path.Combine(Path.GetTempPath(), "dextor_release_downloader_tests", Path.GetRandomFileName());
        var source = Path.Combine(root, "system image.img");
        var destination = Path.Combine(root, "cache", "system.img");
        var payload = "dextor-release-payload";
        var encodedPath = Path.GetFullPath(source)
            .Replace("\\", "/", StringComparison.InvariantCulture)
            .Replace(":", "%3A");

        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(source, payload);
            var expectedSha = ReleaseIntegrity.ComputeSha256(System.Text.Encoding.UTF8.GetBytes(payload));

            foreach (var sourceUri in new[] { $"file://localhost/{encodedPath}", new Uri(source).AbsoluteUri })
            {
                var result = await new ReleaseDownloader().DownloadAsync(sourceUri, destination, expectedSha);

                result.Success.Should().BeFalse(sourceUri);
                result.ErrorMessage.Should().Contain("local drive");
                File.Exists(destination).Should().BeFalse();
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Theory]
    [InlineData(@"\\server.example\share\system.img")]
    [InlineData(@"\\?\C:\images\system.img")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\UNC\server.example\share\system.img")]
    [InlineData("//server.example/share/system.img")]
    [InlineData("file://server.example/share/system.img")]
    [InlineData(@"relative\system.img")]
    [InlineData(@"C:system.img")]
    [InlineData(@"C:\images\system.img:stream")]
    [InlineData("http://dextoros.com/public/system.img")]
    [InlineData("https://mirror.example.com/system.img")]
    [InlineData("https://dextoros.com:8443/public/system.img")]
    [InlineData("ftp://dextoros.com/public/system.img")]
    public async Task OnlyALocalDriveOrDextorosIsRead(string source)
    {
        var root = Path.Combine(Path.GetTempPath(), "dextor_release_downloader_tests", Path.GetRandomFileName());
        var requests = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        }));

        ReleaseDownloader.Classify(source).Should().Be(ReleaseDownloader.SourceKind.Refused);
        var result = await new ReleaseDownloader(client).DownloadAsync(source, Path.Combine(root, "system.img"), new string('a', 64));

        result.Success.Should().BeFalse();
        requests.Should().Be(0);
        Directory.Exists(root).Should().BeFalse("a refused source touches nothing, not even the cache folder");
    }

    [Fact]
    public async Task ALocalImageLargerThanOneBufferIsCopiedInPiecesAndVerified()
    {
        var root = Path.Combine(Path.GetTempPath(), "dextor_release_downloader_tests", Path.GetRandomFileName());
        var source = Path.Combine(root, "DextorOS_1_1_49.iso");
        var destination = Path.Combine(root, "cache", "system.img");
        var payload = new byte[3 * 1024 * 1024 + 123];
        new Random(5).NextBytes(payload);

        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllBytesAsync(source, payload);
            var expectedSha = Convert.ToHexString(SHA256.HashData(payload));

            var first = await new ReleaseDownloader().DownloadAsync(source, destination, expectedSha.ToLowerInvariant());
            var second = await new ReleaseDownloader().DownloadAsync(source, destination, expectedSha);

            first.Success.Should().BeTrue(first.ErrorMessage);
            first.FromCache.Should().BeFalse();
            (await File.ReadAllBytesAsync(destination)).Should().Equal(payload);
            File.Exists(destination + ".tmp").Should().BeFalse();
            second.Success.Should().BeTrue();
            second.FromCache.Should().BeTrue("the cached copy is verified by reading it in pieces too");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task ALocalImageOverTheCeilingIsNotCopied()
    {
        var root = Path.Combine(Path.GetTempPath(), "dextor_release_downloader_tests", Path.GetRandomFileName());
        var source = Path.Combine(root, "DextorOS_1_1_49.iso");
        var destination = Path.Combine(root, "cache", "system.img");
        var payload = new byte[4096];

        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllBytesAsync(source, payload);

            var result = await new ReleaseDownloader { MaxImageBytes = payload.Length - 1 }
                .DownloadAsync(source, destination, Convert.ToHexString(SHA256.HashData(payload)));

            result.Success.Should().BeFalse();
            result.ErrorMessage.Should().Contain("at most");
            File.Exists(destination).Should().BeFalse();
            File.Exists(destination + ".tmp").Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImageFromDextorosIsStreamedHashedAndHeldToTheCeiling(bool announced)
    {
        var root = Path.Combine(Path.GetTempPath(), "dextor_release_downloader_tests", Path.GetRandomFileName());
        var destination = Path.Combine(root, "cache", "system.img");
        var payload = new byte[2 * 1024 * 1024 + 7];
        new Random(6).NextBytes(payload);
        var requested = new List<Uri>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requested.Add(request.RequestUri!);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(payload)) };
            response.Content.Headers.ContentLength = announced ? payload.Length : null;
            return response;
        }));
        const string url = "https://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso";
        var sha256 = Convert.ToHexString(SHA256.HashData(payload));

        try
        {
            var tooSmall = await new ReleaseDownloader(client) { MaxImageBytes = payload.Length - 1 }.DownloadAsync(url, destination, sha256);

            tooSmall.Success.Should().BeFalse();
            tooSmall.ErrorMessage.Should().Contain("at most");
            File.Exists(destination).Should().BeFalse();
            File.Exists(destination + ".tmp").Should().BeFalse();

            var result = await new ReleaseDownloader(client) { MaxImageBytes = payload.Length }.DownloadAsync(url, destination, sha256);

            result.Success.Should().BeTrue(result.ErrorMessage);
            (await File.ReadAllBytesAsync(destination)).Should().Equal(payload);
            requested.Should().OnlyContain(uri => uri.AbsoluteUri == url);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
