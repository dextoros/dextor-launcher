using System.Net;
using System.Security.Cryptography;
using System.Text;

using DexTor.Contracts;
using DexTor.Release;

using FluentAssertions;

using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The signed release statement travels from the image step to the elevated provisioner,
/// which checks it again itself instead of believing the hash in its request.
/// </summary>
public sealed class ImageSignatureHandoffTests
{
    private static readonly TestReleaseKey TestPrivateKeyOwner = new("DexTor OS Test");

    private static readonly ImageSigningKey TestKey = TestPrivateKeyOwner.Public;

    private static readonly byte[] Image = Encoding.UTF8.GetBytes("a DexTor OS image the test key signed");

    private static readonly SignedStatement Signed = TestPrivateKeyOwner.SignImage(Image, "DextorOS_1_1_62.iso", "1.1.62");

    private static HttpClient Server() => new(new Handler(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        HttpContent content = path.EndsWith(ImageSigningKey.StatementSuffix, StringComparison.OrdinalIgnoreCase)
            ? new ByteArrayContent(Signed.Statement)
            : path.EndsWith(ImageSigningKey.SignatureSuffix, StringComparison.OrdinalIgnoreCase)
                ? new ByteArrayContent(Signed.SignatureFile)
                : path.EndsWith("lastversion.link", StringComparison.OrdinalIgnoreCase)
                    ? new StringContent("https://dextoros.com/public/DextorOS_1_1_62.iso")
                    : new ByteArrayContent(Image);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }));

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task ADownloadedAndACachedImageBothComeWithTheStatementThatWasVerified()
    {
        var cacheRoot = Directory.CreateTempSubdirectory("dextor-signature-").FullName;
        try
        {
            using var client = Server();
            var service = new LiveImagePreparationService(client, TestKey, new ImageVersionLedger(Path.Combine(cacheRoot, "ledger", ImageVersionLedger.LedgerFileName)));

            var downloaded = await service.PrepareFromIndexAsync(cacheRoot);
            var cached = await service.InspectCacheFromIndexAsync(cacheRoot);

            downloaded.Success.Should().BeTrue(downloaded.ErrorMessage);
            cached.IsReady.Should().BeTrue();
            foreach (var (statement, signature) in new[] { (downloaded.StatementBase64, downloaded.SignatureBase64), (cached.StatementBase64, cached.SignatureBase64) })
            {
                Convert.FromBase64String(statement!).Should().Equal(Signed.Statement, "it is the published statement, byte for byte");
                Convert.FromBase64String(signature!).Should().Equal(Signed.SignatureFile, "it is the published .dxsig, byte for byte");
                TestKey.VerifyStatement(Convert.FromBase64String(statement!), Convert.FromBase64String(signature!))!.Sha256
                    .Should().Be(downloaded.SourceSha256);
            }
        }
        finally
        {
            Directory.Delete(cacheRoot, recursive: true);
        }
    }

    [Fact]
    public async Task AnImageThatIsNotReadyCarriesNoStatement()
    {
        var cacheRoot = Directory.CreateTempSubdirectory("dextor-signature-").FullName;
        try
        {
            using var client = Server();

            var missing = await new LiveImagePreparationService(client, TestKey, new ImageVersionLedger(Path.Combine(cacheRoot, "ledger", ImageVersionLedger.LedgerFileName))).InspectCacheFromIndexAsync(cacheRoot);

            missing.IsReady.Should().BeFalse();
            missing.StatementBase64.Should().BeNull();
            missing.SignatureBase64.Should().BeNull();
        }
        finally
        {
            Directory.Delete(cacheRoot, recursive: true);
        }
    }

    [Fact]
    public void TheStatementAndItsSignatureArePartOfTheRequestTheProvisionerReads()
    {
        var request = new UsbProvisioningRequest(
            Guid.NewGuid(),
            new UsbPhysicalIdentity(7, "id", "serial", 64L * 1024 * 1024 * 1024, "USB", "Test USB", false, false, false),
            @"C:\cache\DextorOS_1_1_62.iso",
            Convert.ToHexStringLower(SHA256.HashData(Image)),
            32L * 1024 * 1024 * 1024,
            true,
            Convert.ToBase64String(Signed.SignatureFile),
            SystemImageStatement: Convert.ToBase64String(Signed.Statement));

        var read = UsbProvisioningSerializer.DeserializeRequest(UsbProvisioningSerializer.SerializeRequest(request))!;

        read.SystemImageSignature.Should().Be(Convert.ToBase64String(Signed.SignatureFile));
        read.SystemImageStatement.Should().Be(Convert.ToBase64String(Signed.Statement));
        // A request written by a launcher that knew no statement still parses - and is refused later.
        const string older =
            """{"requestId":"00000000-0000-0000-0000-000000000001","device":null,"systemImagePath":"C:\\cache\\latest.iso","expectedSystemImageSha256":"","dataImageSizeBytes":1,"confirmErase":true,"systemImageSignature":"c2ln"}""";
        var parsed = UsbProvisioningSerializer.DeserializeRequest(older)!;
        parsed.SystemImageStatement.Should().BeNull();
        parsed.SystemImageSignature.Should().Be("c2ln");
    }

    [Fact]
    public void AnImageThatIsNotTheSignedOneIsReportedAsAnImageProblemNotAUsbProblem()
    {
        var failure = UsbProvisionerClient.BuildProvisioningFailure(
            new UsbProvisioningResult(
                Guid.NewGuid(),
                UsbProvisioningStatus.FailedBeforeDiskChange,
                "The DexTor OS image is not signed by the DexTor OS Release key; it was not written.",
                Failure: UsbProvisioningFailure.ImageNotAuthentic,
                DiskUnchanged: true),
            @"E:\",
            CreatorActionService.CreateTransaction());

        failure.ErrorMessageKey.Should().Be("launcher.create.error.image");
        failure.ErrorSafetyMessageKey.Should().Be("launcher.create.error.safety.unchanged");
        CreatorActionService.GetCreateErrorSolutionKey(failure.ErrorMessageKey).Should().Be("launcher.action.create.solution.image");
        ((int)UsbProvisioningFailure.ImageNotAuthentic).Should().Be(8, "the value travels between processes as a number; it was appended");
    }
}
