using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

using DexTor.Contracts;
using DexTor.Release;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// What the image download refuses from the server: an older release than one already verified,
/// answers larger than the thing asked for, a server that stops answering, names that are
/// not an image's, and a release statement that is not exactly the signed one of the image offered.
/// </summary>
public sealed class ImageDownloadHardeningTests : IDisposable
{
    private static readonly TestReleaseKey PrivateKeyOwner = new("DexTor OS Test");

    private static readonly ImageSigningKey Key = PrivateKeyOwner.Public;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor_image_hardening_tests", Path.GetRandomFileName());
    private readonly string _cache;
    private readonly ImageVersionLedger _ledger;

    public ImageDownloadHardeningTests()
    {
        _cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(_cache);
        _ledger = new ImageVersionLedger(Path.Combine(_root, ImageVersionLedger.LedgerFileName));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static byte[] Image(int seed, int length = 256 * 1024)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string VersionOf(string fileName) => ImageVersion.TryParseFromFileName(fileName)?.ToString() ?? "0";

    /// <summary>A statement signed by the test key whatever it says, so only the launcher's own checks can refuse it.</summary>
    private static SignedStatement SignAsIs(ImageStatement statement)
    {
        var bytes = statement.ToCanonicalBytes();
        return new SignedStatement(bytes, PrivateKeyOwner.SignStatementBytes(bytes), statement);
    }

    private static string UrlOf(string fileName) => $"https://dextoros.com/public/{fileName}";

    /// <summary>What the server publishes; each part can be replaced to misbehave.</summary>
    private sealed class Release
    {
        private SignedStatement? _signed;

        public required string FileName { get; init; }

        public required byte[] Image { get; init; }

        /// <summary>The statement and its signature; by default the release key's of this image under this name.</summary>
        public SignedStatement Signed
        {
            get => _signed ??= PrivateKeyOwner.SignImage(Image, FileName, VersionOf(FileName));
            init => _signed = value;
        }

        public Func<HttpResponseMessage>? Index { get; init; }

        public Func<HttpResponseMessage>? Statement { get; init; }

        public Func<HttpResponseMessage>? Signature { get; init; }

        public Func<HttpResponseMessage>? Body { get; init; }
    }

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static HttpClient Server(Release release, List<Uri> requested) => new(new StubHandler((request, _) =>
    {
        requested.Add(request.RequestUri!);
        var path = request.RequestUri!.AbsolutePath;
        HttpResponseMessage response;
        if (path.EndsWith("lastversion.link", StringComparison.Ordinal))
        {
            response = release.Index?.Invoke() ?? Ok(new StringContent(UrlOf(release.FileName) + "\n"));
        }
        else if (path.EndsWith(ImageSigningKey.StatementSuffix, StringComparison.Ordinal))
        {
            response = release.Statement?.Invoke() ?? Ok(new ByteArrayContent(release.Signed.Statement));
        }
        else if (path.EndsWith(ImageSigningKey.SignatureSuffix, StringComparison.Ordinal))
        {
            response = release.Signature?.Invoke() ?? Ok(new ByteArrayContent(release.Signed.SignatureFile));
        }
        else if (path.EndsWith(".iso", StringComparison.Ordinal))
        {
            response = release.Body?.Invoke() ?? Ok(new ByteArrayContent(release.Image));
        }
        else
        {
            response = NotFound();
        }

        return Task.FromResult(response);
    }));

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    /// <summary>Content whose length is not announced, like a chunked answer.</summary>
    private sealed class UnannouncedContent(Stream stream) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => stream.CopyToAsync(target);

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Delivers the first bytes and then nothing, for as long as it is waited on.</summary>
    private sealed class StallingStream(byte[] head) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= head.Length)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            var count = Math.Min(buffer.Length, head.Length - _position);
            head.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private LiveImagePreparationService Service(HttpClient client) => new(client, Key, _ledger);

    // ---- the release index ---------------------------------------------------------------

    [Theory]
    [InlineData("http://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso")]
    [InlineData("https://mirror.example.com/DextorOS_1_1_49.iso")]
    [InlineData("https://dextoros.com:8443/public/DextorOS_1_1_49.iso")]
    [InlineData("https://user@dextoros.com/public/DextorOS_1_1_49.iso")]
    [InlineData("ftp://dextoros.com/public/DextorOS_1_1_49.iso")]
    [InlineData("file:///C:/images/DextorOS_1_1_49.iso")]
    [InlineData(@"\\server.example\share\DextorOS_1_1_49.iso")]
    [InlineData(@"C:\images\DextorOS_1_1_49.iso")]
    [InlineData("DextorOS_1_1_49.iso")]
    [InlineData("")]
    public void TheParserGivesOutOnlyAnHttpsAddressOnDextoros(string line)
    {
        LiveImagePreparationService.ParseSourceInfo(line).Should().BeNull();
    }

    [Theory]
    [InlineData("http://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso")]
    [InlineData("https://mirror.example.com/DextorOS_1_1_49.iso")]
    [InlineData("https://dextoros.com:8443/public/DextorOS_1_1_49.iso")]
    public void TheParserAndThePolicyAgreeOnWhatIsUntrusted(string line)
    {
        ImageSourcePolicy.IsTrusted(new Uri(line)).Should().BeFalse();
        var offer = LiveImagePreparationService.ParseIndex(line);
        offer.Rejection.Should().Be(LiveImagePreparationService.IndexRejection.UntrustedAddress);
        offer.Source.Should().BeNull();
        offer.Address.Should().Be(new Uri(line).ToString(), "the error names the address that was refused");
    }

    [Theory]
    [InlineData("https://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso")]
    [InlineData("\uFEFFhttps://dextoros.com/public/1.1.49/DextorOS_1_1_49.iso\r\n")]
    public void EveryAddressTheParserGivesOutIsOneThePolicyTrusts(string line)
    {
        var source = LiveImagePreparationService.ParseSourceInfo(line);

        source.Should().NotBeNull();
        foreach (var address in new[] { source!.SourceUrl, source.StatementUrl, source.SignatureUrl })
        {
            ImageSourcePolicy.IsTrusted(new Uri(address)).Should().BeTrue(address);
        }

        source.SourceFileName.Should().Be("DextorOS_1_1_49.iso");
    }

    [Theory]
    [InlineData("https://dextoros.com/public/setup.exe")]
    [InlineData("https://dextoros.com/public/DextorOS_1_1_49.iso.exe")]
    [InlineData("https://dextoros.com/public/DextorOS_1_1_49")]
    [InlineData("https://dextoros.com/public/")]
    [InlineData("https://dextoros.com/public/..%2F..%2Fstartup.iso")]
    [InlineData("https://dextoros.com/public/a%5Cb.iso")]
    [InlineData("https://dextoros.com/public/NUL.iso")]
    [InlineData("https://dextoros.com/public/image.iso:stream")]
    [InlineData("https://dextoros.com/public/DextorOS_1_1_49.iso?mirror=1")]
    [InlineData("https://dextoros.com/public/DextorOS_1_1_49.iso#part")]
    public void AFileThatIsNotAnImageNameIsNotTakenFromTheIndex(string line)
    {
        var offer = LiveImagePreparationService.ParseIndex(line);

        offer.Source.Should().BeNull();
        offer.Rejection.Should().Be(LiveImagePreparationService.IndexRejection.UnacceptableFile);
    }

    [Fact]
    public async Task AnUnacceptableFileNameStopsBeforeAnythingElseIsRequested()
    {
        var requested = new List<Uri>();
        using var client = Server(
            new Release
            {
                FileName = "x.iso",
                Image = Image(1),
                Index = () => Ok(new StringContent("https://dextoros.com/public/..%2F..%2Fstartup.iso"))
            },
            requested);

        var inspection = await Service(client).InspectCacheFromIndexAsync(_cache);
        var preparation = await Service(client).PrepareFromIndexAsync(_cache);

        inspection.Success.Should().BeFalse();
        preparation.Success.Should().BeFalse();
        preparation.ErrorMessageKey.Should().Be(LiveImagePreparationService.DownloadFailedKey);
        requested.Should().OnlyContain(uri => uri.AbsoluteUri == LiveImagePreparationService.LiveImageSourceIndexUrl);
        Directory.EnumerateFileSystemEntries(_cache).Should().BeEmpty();
    }

    // ---- sizes ---------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIndexLargerThanAnIndexIsNotRead(bool announced)
    {
        var requested = new List<Uri>();
        var huge = new byte[ImageDownloadLimits.MaxIndexBytes + 1];
        Array.Fill(huge, (byte)'a');
        using var client = Server(
            new Release
            {
                FileName = "DextorOS_1_1_49.iso",
                Image = Image(1),
                Index = () => Ok(announced ? new ByteArrayContent(huge) : new UnannouncedContent(new MemoryStream(huge)))
            },
            requested);

        var result = await Service(client).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.DownloadFailedKey);
        requested.Should().ContainSingle("the image, its statement and its signature are not asked for");
    }

    [Fact]
    public async Task AnIndexOfExactlyTheLimitIsStillRead()
    {
        var requested = new List<Uri>();
        var line = UrlOf("DextorOS_1_1_49.iso");
        var padded = line + new string('\n', ImageDownloadLimits.MaxIndexBytes - line.Length);
        var image = Image(1);
        using var client = Server(
            new Release { FileName = "DextorOS_1_1_49.iso", Image = image, Index = () => Ok(new StringContent(padded)) },
            requested);

        var result = await Service(client).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeTrue(result.ErrorMessage);
    }

    [Fact]
    public async Task AStatementLargerThanOneIsNotRead()
    {
        var requested = new List<Uri>();
        var image = Image(1);
        var release = new Release { FileName = "DextorOS_1_1_49.iso", Image = image };
        // The signed statement followed by padding: accepted only if the limit were not applied.
        var padded = release.Signed.Statement.Concat(new byte[ImageDownloadLimits.MaxStatementBytes]).ToArray();
        using var client = Server(
            new Release { FileName = release.FileName, Image = image, Signed = release.Signed, Statement = () => Ok(new UnannouncedContent(new MemoryStream(padded))) },
            requested);

        var result = await Service(client).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        requested.Should().NotContain(new Uri(UrlOf("DextorOS_1_1_49.iso")));
    }

    [Fact]
    public async Task ASignatureFileLargerThanOneIsNotASignature()
    {
        var requested = new List<Uri>();
        var image = Image(1);
        var release = new Release { FileName = "DextorOS_1_1_49.iso", Image = image };
        // A valid signature followed by padding: accepted only if the limit were not applied.
        var padded = release.Signed.SignatureFile.Concat("\n\n\n"u8.ToArray()).ToArray();
        using var client = Server(
            new Release { FileName = release.FileName, Image = image, Signed = release.Signed, Signature = () => Ok(new UnannouncedContent(new MemoryStream(padded))) },
            requested);

        var result = await Service(client).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        requested.Should().NotContain(new Uri(UrlOf("DextorOS_1_1_49.iso")));
    }

    [Fact]
    public async Task AnImageAnnouncedLargerThanTheCeilingIsNotStarted()
    {
        var requested = new List<Uri>();
        var image = Image(1);
        using var client = Server(new Release { FileName = "DextorOS_1_1_49.iso", Image = image }, requested);
        var service = new LiveImagePreparationService(client, Key, _ledger) { MaxImageBytes = image.Length - 1 };

        var result = await service.PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.DownloadFailedKey);
        result.ErrorMessage.Should().Contain("at most");
        Directory.EnumerateFiles(_cache).Select(Path.GetFileName).Should().BeEquivalentTo(["DextorOS_1_1_49.iso.statement.json", "DextorOS_1_1_49.iso.statement.json.dxsig"], "neither the image nor a partial file is left, only the verified statement and signature");
    }

    [Fact]
    public async Task AnImageThatKeepsComingPastTheCeilingIsCutOffAndDiscarded()
    {
        var requested = new List<Uri>();
        var image = Image(1);
        using var client = Server(
            new Release { FileName = "DextorOS_1_1_49.iso", Image = image, Body = () => Ok(new UnannouncedContent(new MemoryStream(image))) },
            requested);
        var service = new LiveImagePreparationService(client, Key, _ledger) { MaxImageBytes = image.Length - 1 };

        var result = await service.PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.DownloadFailedKey);
        Directory.EnumerateFiles(_cache).Select(Path.GetFileName).Should().BeEquivalentTo(["DextorOS_1_1_49.iso.statement.json", "DextorOS_1_1_49.iso.statement.json.dxsig"], "what arrived is not kept for a resume, only the verified statement and signature");
    }

    [Fact]
    public void TheCeilingsAreWhatTheRealFilesNeedAndNoMore()
    {
        ImageDownloadLimits.MaxIndexBytes.Should().BeInRange(512, 16 * 1024);
        ImageDownloadLimits.MaxStatementBytes.Should().Be(ImageStatement.MaxBytes);
        ImageDownloadLimits.SignatureFileBytes.Should().Be(ImageSigningKey.SignatureFileBytes);
        ImageDownloadLimits.MaxImageBytes.Should().BeInRange(4L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024);
    }

    // ---- timeouts ------------------------------------------------------------------------

    [Fact]
    public async Task AServerThatNeverAnswersTheIndexIsGivenUpOn()
    {
        using var client = new HttpClient(new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var service = new LiveImagePreparationService(client, Key, _ledger) { SmallResponseTimeout = TimeSpan.FromMilliseconds(200) };

        var result = await service.PrepareFromIndexAsync(_cache).WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not answered");
    }

    [Fact]
    public async Task AStatementAnswerThatStopsHalfWayIsGivenUpOn()
    {
        var requested = new List<Uri>();
        using var client = Server(
            new Release
            {
                FileName = "DextorOS_1_1_49.iso",
                Image = Image(1),
                Statement = () => Ok(new UnannouncedContent(new StallingStream("abc"u8.ToArray())))
            },
            requested);
        var service = new LiveImagePreparationService(client, Key, _ledger) { SmallResponseTimeout = TimeSpan.FromMilliseconds(200) };

        var result = await service.PrepareFromIndexAsync(_cache).WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeFalse();
        requested.Should().NotContain(new Uri(UrlOf("DextorOS_1_1_49.iso")));
    }

    [Fact]
    public async Task AnImageDownloadThatStandsStillIsBrokenOffAndKeepsWhatArrived()
    {
        var requested = new List<Uri>();
        var image = Image(1);
        var arrived = image[..(100 * 1024)];
        using var client = Server(
            new Release
            {
                FileName = "DextorOS_1_1_49.iso",
                Image = image,
                Body = () =>
                {
                    var response = Ok(new StreamContent(new StallingStream(arrived)));
                    response.Content.Headers.ContentLength = image.Length;
                    response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
                    return response;
                }
            },
            requested);
        var service = new LiveImagePreparationService(client, Key, _ledger) { StallTimeout = TimeSpan.FromMilliseconds(300) };

        var result = await service.PrepareFromIndexAsync(_cache).WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.DownloadFailedKey);
        new FileInfo(Path.Combine(_cache, "DextorOS_1_1_49.iso.tmp")).Length.Should().Be(arrived.Length, "the next attempt resumes from here");
    }

    // ---- rollback ------------------------------------------------------------------------

    [Fact]
    public async Task AnOlderReleaseThanTheOneVerifiedHereIsRefusedAndTheNewerImageStays()
    {
        var newer = Image(49);
        var older = Image(48);
        using (var client = Server(new Release { FileName = "DextorOS_1_1_49.iso", Image = newer }, []))
        {
            (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue();
        }

        var requested = new List<Uri>();
        using var rolledBack = Server(new Release { FileName = "DextorOS_1_1_48.iso", Image = older }, requested);

        var inspection = await Service(rolledBack).InspectCacheFromIndexAsync(_cache);
        var preparation = await Service(rolledBack).PrepareFromIndexAsync(_cache);

        inspection.Success.Should().BeFalse();
        inspection.ErrorMessageKey.Should().Be(LiveImagePreparationService.RollbackKey);
        preparation.Success.Should().BeFalse();
        preparation.ErrorMessageKey.Should().Be(LiveImagePreparationService.RollbackKey);
        preparation.ErrorMessage.Should().Contain("1.1.48").And.Contain("1.1.49");
        requested.Should().NotContain(new Uri(UrlOf("DextorOS_1_1_48.iso")), "the older image is not downloaded");
        File.ReadAllBytes(Path.Combine(_cache, "DextorOS_1_1_49.iso")).Should().Equal(newer, "the verified newer image is not cleaned away");
        File.Exists(Path.Combine(_cache, "DextorOS_1_1_48.iso")).Should().BeFalse();
    }

    [Fact]
    public async Task TheSameAndANewerReleaseAreAccepted()
    {
        var current = Image(49);
        using (var client = Server(new Release { FileName = "DextorOS_1_1_49.iso", Image = current }, []))
        {
            (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue();
            (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue("the same release again");
            (await Service(client).InspectCacheFromIndexAsync(_cache)).IsReady.Should().BeTrue();
        }

        using var next = Server(new Release { FileName = "DextorOS_1_1_50.iso", Image = Image(50) }, []);
        var result = await Service(next).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeTrue(result.ErrorMessage);
        _ledger.Check("DextorOS_1_1_49.iso", Sha256Hex(current)).Accepted.Should().BeFalse("1.1.49 is now behind");
    }

    [Fact]
    public async Task AnImageVerifiedBeforeIsNotAcceptedAgainUnderANewerName()
    {
        var old = Image(48);
        using (var client = Server(new Release { FileName = "DextorOS_1_1_48.iso", Image = old }, []))
        {
            (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue();
        }

        using (var client = Server(new Release { FileName = "DextorOS_1_1_49.iso", Image = Image(49) }, []))
        {
            (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue();
        }

        // The old image, still validly signed, published again as "1.2.0".
        var requested = new List<Uri>();
        using var renamed = Server(new Release { FileName = "DextorOS_1_2_0.iso", Image = old }, requested);
        var result = await Service(renamed).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.RollbackKey);
        requested.Should().NotContain(new Uri(UrlOf("DextorOS_1_2_0.iso")));
    }

    [Fact]
    public async Task AnImageThatFailsItsChecksIsNotRemembered()
    {
        var image = Image(50);
        using var client = Server(
            new Release { FileName = "DextorOS_1_1_50.iso", Image = image, Body = () => Ok(new ByteArrayContent(Image(7))) },
            []);

        var result = await Service(client).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.ChecksumFailedKey);
        File.Exists(Path.Combine(_root, ImageVersionLedger.LedgerFileName)).Should().BeFalse("only a verified image raises the floor");
    }

    [Fact]
    public async Task AFreshInstallationAcceptsWhateverSignedReleaseTheIndexNames()
    {
        // What the check cannot do: with nothing verified yet there is nothing to compare to.
        using var client = Server(new Release { FileName = "DextorOS_1_1_40.iso", Image = Image(40) }, []);

        (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task AnOldImageNeverSeenHereIsRefusedUnderANewerNameBecauseTheNameIsSigned()
    {
        // The hole a version taken from the file name alone left open: an old release, with its
        // own genuine statement, published again under a newer name. The statement names the
        // file it was made for, so the renamed one is refused before it is downloaded.
        using (var client = Server(new Release { FileName = "DextorOS_1_1_49.iso", Image = Image(49) }, []))
        {
            (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue();
        }

        var old = Image(30);
        var requested = new List<Uri>();
        using var renamed = Server(
            new Release { FileName = "DextorOS_1_1_50.iso", Image = old, Signed = PrivateKeyOwner.SignImage(old, "DextorOS_1_1_30.iso", "1.1.30") },
            requested);

        var result = await Service(renamed).PrepareFromIndexAsync(_cache);

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        requested.Should().NotContain(new Uri(UrlOf("DextorOS_1_1_50.iso")));
    }

    // ---- the signed release statement ----------------------------------------------------

    /// <summary>Prepares the cache from a server publishing <paramref name="release"/>.</summary>
    private async Task<(LiveImagePreparationResult Result, List<Uri> Requested)> PrepareAsync(Release release)
    {
        var requested = new List<Uri>();
        using var client = Server(release, requested);
        return (await Service(client).PrepareFromIndexAsync(_cache), requested);
    }

    private void TheImageWasNeitherDownloadedNorKept(List<Uri> requested, string fileName = "DextorOS_1_1_49.iso")
    {
        requested.Should().NotContain(new Uri(UrlOf(fileName)), "the statement is checked before the image is downloaded");
        File.Exists(Path.Combine(_cache, fileName)).Should().BeFalse();
    }

    [Fact]
    public async Task ImageFromAVerifiedStatementIsAcceptedAndKeptWithItsPair()
    {
        var image = Image(1);
        var release = new Release { FileName = "DextorOS_1_1_49.iso", Image = image };

        var (result, requested) = await PrepareAsync(release);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.SourceSha256.Should().Be(Sha256Hex(image));
        result.SigningKey.Should().Be($"{Key.Name} · {Key.ShortFingerprint}");
        Convert.FromBase64String(result.StatementBase64!).Should().Equal(release.Signed.Statement);
        Convert.FromBase64String(result.SignatureBase64!).Should().Equal(release.Signed.SignatureFile);
        File.ReadAllBytes(Path.Combine(_cache, "DextorOS_1_1_49.iso.statement.json")).Should().Equal(release.Signed.Statement);
        File.ReadAllBytes(Path.Combine(_cache, "DextorOS_1_1_49.iso.statement.json.dxsig")).Should().Equal(release.Signed.SignatureFile);
        requested.Select(uri => uri.AbsoluteUri).Should().Equal(
            LiveImagePreparationService.LiveImageSourceIndexUrl,
            UrlOf("DextorOS_1_1_49.iso.statement.json"),
            UrlOf("DextorOS_1_1_49.iso.statement.json.dxsig"),
            UrlOf("DextorOS_1_1_49.iso"));
    }

    [Fact]
    public async Task AnEditedStatementIsRefused()
    {
        // Signed for one image, then given another image's digests: the signature no longer
        // covers the bytes.
        var image = Image(1);
        var genuine = PrivateKeyOwner.SignImage(Image(2), "DextorOS_1_1_49.iso", "1.1.49");
        var edited = TestReleaseKey.StatementFor(image, "DextorOS_1_1_49.iso", "1.1.49");

        var (result, requested) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = image,
            Signed = genuine with { Statement = edited.ToCanonicalBytes() }
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        TheImageWasNeitherDownloadedNorKept(requested);
    }

    [Theory]
    [InlineData("extra space")]
    [InlineData("reordered keys")]
    public async Task ANonCanonicalStatementIsRefusedEvenWhenItsSignatureHolds(string form)
    {
        var image = Image(1);
        var content = TestReleaseKey.StatementFor(image, "DextorOS_1_1_49.iso", "1.1.49");
        var canonical = System.Text.Encoding.UTF8.GetString(content.ToCanonicalBytes());
        var text = form == "extra space"
            ? canonical.Replace("\"name\":", "\"name\": ", StringComparison.Ordinal)
            : "{\"name\":\"" + content.Name + "\",\"format\":\"" + ImageStatement.FormatName
                + "\",\"sha256\":\"" + content.Sha256 + "\",\"sha512\":\"" + content.Sha512
                + "\",\"size\":" + content.Size + ",\"version\":\"" + content.Version + "\"}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        bytes.Should().NotEqual(content.ToCanonicalBytes());

        var (result, requested) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = image,
            // The release key's genuine signature of exactly these bytes: only the form is wrong.
            Signed = new SignedStatement(bytes, PrivateKeyOwner.SignStatementBytes(bytes), content)
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        TheImageWasNeitherDownloadedNorKept(requested);
    }

    [Fact]
    public async Task AnImageWhoseSizeIsNotTheStatementsIsRefusedAndNotKept()
    {
        var image = Image(1);
        var statement = TestReleaseKey.StatementFor(image, "DextorOS_1_1_49.iso", "1.1.49");

        var (result, _) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = image,
            Signed = SignAsIs(statement with { Size = statement.Size + 1 })
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.ChecksumFailedKey);
        File.Exists(Path.Combine(_cache, "DextorOS_1_1_49.iso")).Should().BeFalse();
    }

    [Fact]
    public async Task AnImageWhoseSha256IsNotTheStatementsIsRefusedAndNotKept()
    {
        var image = Image(1);
        var statement = TestReleaseKey.StatementFor(image, "DextorOS_1_1_49.iso", "1.1.49");

        var (result, _) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = image,
            Signed = SignAsIs(statement with { Sha256 = Sha256Hex(Image(2)) })
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.ChecksumFailedKey);
        File.Exists(Path.Combine(_cache, "DextorOS_1_1_49.iso")).Should().BeFalse();
    }

    [Fact]
    public async Task AnImageWhoseSha512IsNotTheStatementsIsRefusedAndNotKept()
    {
        // Size and SHA-256 are right: the SHA-512 is checked as well, not instead.
        var image = Image(1);
        var statement = TestReleaseKey.StatementFor(image, "DextorOS_1_1_49.iso", "1.1.49");

        var (result, _) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = image,
            Signed = SignAsIs(statement with { Sha512 = Convert.ToHexStringLower(SHA512.HashData(Image(2))) })
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.ChecksumFailedKey);
        File.Exists(Path.Combine(_cache, "DextorOS_1_1_49.iso")).Should().BeFalse();
    }

    [Fact]
    public async Task AStatementOfAnotherFileNameIsRefused()
    {
        var image = Image(1);

        var (result, requested) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = image,
            Signed = PrivateKeyOwner.SignImage(image, "DextorOS_1_1_49b.iso", "1.1.49")
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        result.ErrorMessage.Should().Contain("DextorOS_1_1_49b.iso");
        TheImageWasNeitherDownloadedNorKept(requested);
    }

    [Fact]
    public async Task AStatementOfAnotherVersionIsRefused()
    {
        var image = Image(1);

        var (result, requested) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = image,
            Signed = PrivateKeyOwner.SignImage(image, "DextorOS_1_1_49.iso", "1.1.48")
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        result.ErrorMessage.Should().Contain("1.1.48");
        TheImageWasNeitherDownloadedNorKept(requested);
    }

    [Fact]
    public async Task AMissingDxsigIsRefusedWithNoFallback()
    {
        var (result, requested) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = Image(1),
            Signature = NotFound
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        TheImageWasNeitherDownloadedNorKept(requested);
        requested.Should().NotContain(uri => uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal)
            || uri.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal), "nothing else is asked for in its place");
        Directory.EnumerateFiles(_cache).Should().BeEmpty("a statement without its signature is not kept");
    }

    [Fact]
    public async Task AMissingStatementIsRefusedWithNoFallback()
    {
        var (result, requested) = await PrepareAsync(new Release
        {
            FileName = "DextorOS_1_1_49.iso",
            Image = Image(1),
            Statement = NotFound
        });

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        TheImageWasNeitherDownloadedNorKept(requested);
    }

    [Fact]
    public async Task TheOldIsoSigAloneIsRefused()
    {
        // A server that still publishes only the retired .sha256 and .sig: neither is asked for,
        // and without a statement and its .dxsig nothing is downloaded.
        var image = Image(1);
        var requested = new List<Uri>();
        using var client = new HttpClient(new StubHandler((request, _) =>
        {
            requested.Add(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(
                path.EndsWith("lastversion.link", StringComparison.Ordinal) ? Ok(new StringContent(UrlOf("DextorOS_1_1_49.iso")))
                : path.EndsWith(".iso.sha256", StringComparison.Ordinal) ? Ok(new StringContent(Sha256Hex(image)))
                : path.EndsWith(".iso.sig", StringComparison.Ordinal) ? Ok(new ByteArrayContent(RandomNumberGenerator.GetBytes(72)))
                : path.EndsWith(".iso", StringComparison.Ordinal) ? Ok(new ByteArrayContent(image))
                : NotFound());
        }));

        var preparation = await Service(client).PrepareFromIndexAsync(_cache);
        var inspection = await Service(client).InspectCacheFromIndexAsync(_cache);

        preparation.Success.Should().BeFalse();
        preparation.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        inspection.Success.Should().BeFalse();
        inspection.ErrorMessageKey.Should().Be(LiveImagePreparationService.SignatureFailedKey);
        TheImageWasNeitherDownloadedNorKept(requested);
        requested.Should().NotContain(uri => uri.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal)
            || uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACachedImageThatItsKeptStatementDoesNotDescribeIsNotUsed()
    {
        var image = Image(1);
        using (var client = Server(new Release { FileName = "DextorOS_1_1_49.iso", Image = image }, []))
        {
            (await Service(client).PrepareFromIndexAsync(_cache)).Success.Should().BeTrue();
        }

        // The cached image changed afterwards, keeping its size and its name.
        var changed = (byte[])image.Clone();
        changed[^1] ^= 1;
        File.WriteAllBytes(Path.Combine(_cache, "DextorOS_1_1_49.iso"), changed);
        using var offline = Server(new Release { FileName = "DextorOS_1_1_49.iso", Image = image, Body = NotFound }, []);

        var inspection = await Service(offline).InspectCacheFromIndexAsync(_cache);
        var preparation = await Service(offline).PrepareFromIndexAsync(_cache);

        inspection.IsReady.Should().BeFalse();
        preparation.Success.Should().BeFalse();
        File.Exists(Path.Combine(_cache, "DextorOS_1_1_49.iso")).Should().BeFalse("the changed copy is deleted, not used");
    }
}

public sealed class ImageVersionLedgerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor_image_ledger_tests", Path.GetRandomFileName());
    private readonly string _path;

    public ImageVersionLedgerTests()
    {
        _path = Path.Combine(_root, "state", ImageVersionLedger.LedgerFileName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static string Sha(char digit) => new(digit, 64);

    [Fact]
    public void NothingVerifiedYetAcceptsAnything()
    {
        var ledger = new ImageVersionLedger(_path);

        var verdict = ledger.Check("DextorOS_1_1_49.iso", Sha('a'));
        verdict.Accepted.Should().BeTrue();
        verdict.Highest.Should().BeNull();
        verdict.Offered!.ToString().Should().Be("1.1.49");
        ledger.Check("latest.iso", Sha('a')).Accepted.Should().BeTrue();
        File.Exists(_path).Should().BeFalse("checking writes nothing");
    }

    [Fact]
    public void TheHighestVerifiedVersionIsTheFloorAcrossRestarts()
    {
        new ImageVersionLedger(_path).Record("DextorOS_1_1_49.iso", Sha('a'));
        var ledger = new ImageVersionLedger(_path);

        ledger.Check("DextorOS_1_1_48.iso", Sha('b')).Accepted.Should().BeFalse();
        ledger.Check("DextorOS_1_1_9.iso", Sha('b')).Accepted.Should().BeFalse("9 is below 49: numbers, not text");
        ledger.Check("DextorOS_1_0_99.iso", Sha('b')).Accepted.Should().BeFalse();
        ledger.Check("DextorOS_1_1_49.iso", Sha('a')).Accepted.Should().BeTrue();
        ledger.Check("DextorOS_1_1_49.iso", Sha('b')).Accepted.Should().BeTrue("the same version published again");
        ledger.Check("DextorOS_1_1_50.iso", Sha('b')).Accepted.Should().BeTrue();
        ledger.Check("DextorOS_1_2_0.iso", Sha('b')).Accepted.Should().BeTrue();
        ledger.Check("DextorOS_1_1_48.iso", Sha('b')).Highest!.ToString().Should().Be("1.1.49");
    }

    [Fact]
    public void RecordingAnOlderImageDoesNotLowerTheFloor()
    {
        var ledger = new ImageVersionLedger(_path);
        ledger.Record("DextorOS_1_1_49.iso", Sha('a'));
        ledger.Record("DextorOS_1_1_40.iso", Sha('b'));

        ledger.Check("DextorOS_1_1_48.iso", Sha('c')).Accepted.Should().BeFalse();
    }

    [Fact]
    public void AKnownImageKeepsTheVersionItWasFirstSeenUnder()
    {
        var ledger = new ImageVersionLedger(_path);
        ledger.Record("DextorOS_1_1_48.iso", Sha('a'));
        ledger.Record("DextorOS_1_1_49.iso", Sha('b'));
        ledger.Record("DextorOS_9_9_9.iso", Sha('a'));

        var verdict = ledger.Check("DextorOS_9_9_9.iso", Sha('a').ToUpperInvariant());

        verdict.Accepted.Should().BeFalse();
        verdict.Offered!.ToString().Should().Be("1.1.48");
        ledger.Check("DextorOS_1_1_49.iso", Sha('c')).Accepted.Should().BeTrue("the renamed image did not raise the floor to 9.9.9");
    }

    [Fact]
    public void ANameWithoutAVersionIsRefusedOnceThereIsAFloorUnlessItIsTheNewestImageItself()
    {
        var ledger = new ImageVersionLedger(_path);
        ledger.Record("latest.iso", Sha('a'));
        File.Exists(_path).Should().BeFalse("a name without a version records nothing");

        ledger.Record("DextorOS_1_1_49.iso", Sha('b'));

        ledger.Check("latest.iso", Sha('c')).Accepted.Should().BeFalse();
        ledger.Check("latest.iso", Sha('b')).Accepted.Should().BeTrue();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"schema\":2,\"highest\":\"9.9.9\"}")]
    [InlineData("null")]
    [InlineData("")]
    public void AnUnreadableLedgerCountsAsNothingVerifiedAndIsWrittenAnew(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, content);
        var ledger = new ImageVersionLedger(_path);

        ledger.Check("DextorOS_1_1_1.iso", Sha('a')).Accepted.Should().BeTrue();
        ledger.Record("DextorOS_1_1_49.iso", Sha('a'));

        new ImageVersionLedger(_path).Check("DextorOS_1_1_48.iso", Sha('b')).Accepted.Should().BeFalse();
    }

    [Fact]
    public void AFloorWrittenWithoutItsImagesStillHolds()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "{\"schema\":1,\"highest\":\"1.1.49\",\"images\":[{\"version\":\"bad\",\"sha256\":\"zz\"}]}");

        new ImageVersionLedger(_path).Check("DextorOS_1_1_48.iso", Sha('b')).Accepted.Should().BeFalse();
    }

    [Fact]
    public void OnlyTheLatestImagesAreKeptAndTheFloorStays()
    {
        var ledger = new ImageVersionLedger(_path);
        for (var index = 0; index < ImageVersionLedger.MaxImages + 8; index++)
        {
            ledger.Record($"DextorOS_1_1_{index}.iso", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(index))));
        }

        new FileInfo(_path).Length.Should().BeLessThan(16 * 1024);
        ledger.Check("DextorOS_1_1_5.iso", Sha('a')).Highest!.ToString().Should().Be($"1.1.{ImageVersionLedger.MaxImages + 7}");
        Directory.EnumerateFiles(Path.GetDirectoryName(_path)!).Should().ContainSingle("no temporary file is left behind");
    }
}
