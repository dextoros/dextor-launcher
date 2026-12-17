using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

using DexTor.Contracts;
using DexTor.Release;

using FluentAssertions;

using Xunit;

namespace DexTor.Provisioner.Tests;

/// <summary>
/// What the elevated provisioner believes of the things an unelevated program hands it.
/// </summary>
/// <remarks>
/// The request, the image and - before - the diskpart script all lay in folders any program of
/// the same user can write to, and could be swapped while the Windows prompt was on screen.
/// These tests pin what each of them is now held to.
/// </remarks>
public sealed class ElevatedTrustTests : IDisposable
{
    private static readonly TestReleaseKey TestPrivateKeyOwner = new("DexTor OS Test");

    private static readonly ImageSigningKey TestKey = TestPrivateKeyOwner.Public;

    private readonly string _directory = Directory.CreateTempSubdirectory("dextor-trust-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The release statement of <paramref name="image"/> and its <c>.dxsig</c>, as the release process publishes them.</summary>
    private static SignedStatement Sign(byte[] image, TestReleaseKey? key = null) => (key ?? TestPrivateKeyOwner).SignImage(image);

    /// <summary>A statement signed by the test key whatever it says, so only the provisioner's own checks can refuse it.</summary>
    private static SignedStatement SignAsIs(ImageStatement statement)
    {
        var bytes = statement.ToCanonicalBytes();
        return new SignedStatement(bytes, TestPrivateKeyOwner.SignStatementBytes(bytes), statement);
    }

    /// <summary>Opens the image with the pair as the request carries it: base64 of each file.</summary>
    private static VerifiedImage Open(string path, SignedStatement signed, string? expectedSha256Hex, ImageSigningKey key) =>
        VerifiedImage.Open(path, Convert.ToBase64String(signed.Statement), Convert.ToBase64String(signed.SignatureFile), expectedSha256Hex, key);

    private string ImageFile(byte[] content)
    {
        var path = Path.Combine(_directory, $"image-{Guid.NewGuid():N}.iso");
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] Bytes(int length, int seed = 7)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    [Fact]
    public void AnImageTheKeySignedIsAcceptedWhateverTheRequestSaysItsHashIs()
    {
        var content = Bytes(3 * 1024 * 1024 + 517);
        var path = ImageFile(content);

        using var image = Open(path, Sign(content), expectedSha256Hex: null, TestKey);

        image.Length.Should().Be(content.Length);
        image.Sha256.Should().Equal(SHA256.HashData(content), "the digest is computed here, not taken from the request");
    }

    [Fact]
    public void AForeignImageIsRefusedEvenWhenTheRequestNamesItsOwnHash()
    {
        // The attack the audit describes: the request is swapped to point at another image
        // and carries that image's hash, so comparing with the "expected" hash proves nothing.
        var genuine = Bytes(64 * 1024, seed: 1);
        var foreign = Bytes(64 * 1024, seed: 2);
        var path = ImageFile(foreign);
        var foreignHash = Convert.ToHexString(SHA256.HashData(foreign));

        var open = () => Open(path, Sign(genuine), foreignHash, TestKey);

        open.Should().Throw<ImageAuthenticityException>().WithMessage("*not the one its release statement*DexTor OS Test key describes*");
    }

    [Theory]
    [InlineData("size")]
    [InlineData("sha256")]
    [InlineData("sha512")]
    public void APairThatDoesNotDescribeTheImageIsRefused(string wrong)
    {
        // Signed by the key, but one of the three things it states is not this image's.
        var content = Bytes(64 * 1024);
        var path = ImageFile(content);
        var actual = TestReleaseKey.StatementFor(content);
        var statement = wrong switch
        {
            "size" => actual with { Size = actual.Size - 1 },
            "sha256" => actual with { Sha256 = Convert.ToHexStringLower(SHA256.HashData(Bytes(16))) },
            _ => actual with { Sha512 = Convert.ToHexStringLower(SHA512.HashData(Bytes(16))) }
        };

        var open = () => Open(path, SignAsIs(statement), null, TestKey);

        open.Should().Throw<ImageAuthenticityException>().WithMessage("*not the one its release statement*describes*");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("not base64 !!", "not base64 !!")]
    [InlineData("AAAA", "AAAA")]
    [InlineData("statement", null)]
    [InlineData(null, "signature")]
    public void AnImageWithoutAValidSignedStatementIsRefused(string? statement, string? signature)
    {
        var content = Bytes(4096);
        var path = ImageFile(content);
        var signed = Sign(content);
        statement = statement == "statement" ? Convert.ToBase64String(signed.Statement) : statement;
        signature = signature == "signature" ? Convert.ToBase64String(signed.SignatureFile) : signature;

        var open = () => VerifiedImage.Open(path, statement, signature, expectedSha256Hex: null, TestKey);

        open.Should().Throw<ImageAuthenticityException>();
    }

    [Fact]
    public void AnEditedStatementIsRefused()
    {
        var content = Bytes(4096);
        var path = ImageFile(content);
        var signed = Sign(content);
        var edited = (signed.Content with { Version = "9.9.9" }).ToCanonicalBytes();

        var open = () => Open(path, signed with { Statement = edited }, null, TestKey);

        open.Should().Throw<ImageAuthenticityException>().WithMessage("*not signed by the DexTor OS Test key*");
    }

    [Fact]
    public void ARequestCarryingMoreThanAStatementAndASignatureIsRefusedUnread()
    {
        var content = Bytes(4096);
        var path = ImageFile(content);
        var signed = Sign(content);
        var statement = Convert.ToBase64String(signed.Statement);
        var signature = Convert.ToBase64String(signed.SignatureFile);
        var padded = signature + new string('A', 4);

        var longStatement = () => VerifiedImage.Open(path, statement + new string('A', VerifiedImage.MaxStatementBase64Length), signature, null, TestKey);
        var longSignature = () => VerifiedImage.Open(path, statement, padded, null, TestKey);

        longStatement.Should().Throw<ImageAuthenticityException>();
        longSignature.Should().Throw<ImageAuthenticityException>();
        signature.Length.Should().Be(VerifiedImage.SignatureBase64Length);
    }

    [Fact]
    public void ASignatureOfAnotherKeyIsRefusedAndTheProductTrustsOnlyTheReleaseKey()
    {
        var content = Bytes(4096);
        var path = ImageFile(content);
        var stranger = new TestReleaseKey("Stranger");

        var byStranger = () => Open(path, Sign(content, stranger), null, TestKey);
        var testKeyAgainstRelease = () => Open(path, Sign(content), null, ImageSigningKey.Release);

        byStranger.Should().Throw<ImageAuthenticityException>();
        testKeyAgainstRelease.Should().Throw<ImageAuthenticityException>().WithMessage("*DexTor OS Release*");
    }

    [Fact]
    public void AnImageThatIsNotTheOneTheLauncherVerifiedIsRefused()
    {
        var content = Bytes(4096);
        var path = ImageFile(content);

        var open = () => Open(path, Sign(content), new string('a', 64), TestKey);

        open.Should().Throw<ImageAuthenticityException>().WithMessage("*hash changed*");
    }

    [Fact]
    public void AMissingImageIsReportedAsMissing()
    {
        var open = () => VerifiedImage.Open(Path.Combine(_directory, "absent.iso"), "AAAA", "AAAA", null, TestKey);

        open.Should().Throw<InvalidOperationException>().WithMessage("*missing*");
    }

    [Fact]
    public void TheVerifiedImageCannotBeChangedReplacedOrRemovedWhileItIsHeld()
    {
        var content = Bytes(128 * 1024);
        var path = ImageFile(content);
        var other = ImageFile(Bytes(128 * 1024, seed: 9));

        using (Open(path, Sign(content), null, TestKey))
        {
            var write = () => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();
            var delete = () => File.Delete(path);
            var rename = () => File.Move(path, path + ".moved");
            var replace = () => File.Move(other, path, overwrite: true);

            write.Should().Throw<IOException>();
            delete.Should().Throw<IOException>();
            rename.Should().Throw<IOException>();
            replace.Should().Throw<Exception>().Which.Should().Match(e => e is IOException || e is UnauthorizedAccessException);
            File.ReadAllBytes(path).Should().Equal(content, "readers are still welcome");
        }

        File.Delete(path);
        File.Exists(path).Should().BeFalse("the hold ends with the creation");
    }

    [Fact]
    public void AnImageSomebodyHoldsOpenForWritingIsNotAccepted()
    {
        var content = Bytes(4096);
        var path = ImageFile(content);
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var open = () => Open(path, Sign(content), null, TestKey);

        open.Should().Throw<InvalidOperationException>("a writer could change the bytes after they were checked")
            .WithMessage("*could not be opened for checking*")
            .Which.InnerException.Should().BeNull("a sharing violation on the image must not be read as a busy USB drive");
    }

    [Fact]
    public void EveryReaderReadsTheHeldFileAtItsOwnPosition()
    {
        var content = Bytes(2 * 1024 * 1024 + 1000);
        var path = ImageFile(content);
        using var image = Open(path, Sign(content), null, TestKey);
        using var first = image.OpenStream();
        using var second = image.OpenStream();

        var head = new byte[1000];
        first.ReadExactly(head);
        second.Position = content.Length - 1000;
        var tail = new byte[1000];
        second.ReadExactly(tail);
        var whole = new MemoryStream();
        first.Position = 0;
        first.CopyTo(whole);

        head.Should().Equal(content[..1000]);
        tail.Should().Equal(content[^1000..]);
        whole.ToArray().Should().Equal(content);
        second.Read(new byte[10]).Should().Be(0, "the end of the image is the end of the stream");
        first.Length.Should().Be(content.Length);
    }

    [Fact]
    public async Task TheReadBackFailsWhenTheImageNoLongerHashesToTheSignedDigest()
    {
        const int isoSectors = 32 * 1024;
        const int diskSectors = 128 * 1024;
        await using var image = HybridGptDiskWriterTests.BuildHybridImage(isoSectors);
        await using var disk = new MemoryStream(new byte[diskSectors * HybridGptDiskWriter.SectorSize], writable: true);
        await HybridGptDiskWriter.WriteAsync(image, disk, disk.Length, verify: false);
        var signedDigest = SHA256.HashData(image.ToArray());

        await HybridGptDiskWriter.VerifyAsync(image, disk, expectedImageSha256: signedDigest);

        // The stick still matches the file byte for byte - but the file is not the signed one.
        var changed = () => HybridGptDiskWriter.VerifyAsync(image, disk, expectedImageSha256: SHA256.HashData("another image"u8));
        await changed.Should().ThrowAsync<ImageAuthenticityException>();
    }

    [Fact]
    public void TheVerifiedImageIsInspectedAndCopiedThroughItsHandle()
    {
        var content = Bytes(5 * 1024 * 1024 + 2048);
        var path = ImageFile(content);
        var destination = Path.Combine(_directory, "copy.img");
        using var image = Open(path, Sign(content), null, TestKey);

        using (var source = image.OpenStream())
        {
            source.Position = 1234;
            UnbufferedFile.Copy(source, destination, progress: null, CancellationToken.None);
        }

        File.ReadAllBytes(destination).Should().Equal(content, "the copy starts at the beginning whatever the reader's position");
    }

    [Fact]
    public void TheDiskPartScriptIsNotInTheUsersTemporaryFolder()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        ProtectedScriptFile.DefaultBaseDirectory.Should().Be(Path.Combine(windows, "Temp"));
        ProtectedScriptFile.DefaultBaseDirectory.Should().NotStartWith(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "the user's profile is writable without administrator rights");
        ProtectedScriptFile.AllowedAccounts().Should().BeEquivalentTo(
        [
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)
        ]);
    }

    [Fact]
    public void TheDiskPartScriptFolderIsOpenToAdministratorsOnlyAndRemovedAfterUse()
    {
        const string script = "select disk 7\r\nattributes disk clear readonly\r\nexit\r\n";
        using var identity = WindowsIdentity.GetCurrent();
        string directory;

        // The test account is added so the test can run without administrator rights; the
        // product passes nobody.
        using (var file = ProtectedScriptFile.Create(script, _directory, identity.User))
        {
            directory = Path.GetDirectoryName(file.Path)!;
            File.ReadAllBytes(file.Path).Should().Equal(Encoding.ASCII.GetBytes(script));
            Path.GetFileName(directory).Should().MatchRegex("^dextor-[0-9a-f]{32}$", "a name nobody can prepare in advance");

            var security = new DirectoryInfo(directory).GetAccessControl();
            security.AreAccessRulesProtected.Should().BeTrue("nothing is inherited from the folder above");
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
            rules.Should().OnlyContain(rule => !rule.IsInherited && rule.AccessControlType == AccessControlType.Allow);
            rules.Select(rule => (SecurityIdentifier)rule.IdentityReference).Distinct().Should().BeEquivalentTo(
                ProtectedScriptFile.AllowedAccounts(identity.User));

            var fileRules = new FileInfo(file.Path).GetAccessControl()
                .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
            fileRules.Select(rule => (SecurityIdentifier)rule.IdentityReference).Distinct().Should().BeEquivalentTo(
                ProtectedScriptFile.AllowedAccounts(identity.User), "the script inherits the folder's list and nothing else");
        }

        Directory.Exists(directory).Should().BeFalse();
    }

    private string RequestFile(out string sha256, string? content = null)
    {
        content ??= UsbProvisioningSerializer.SerializeRequest(new UsbProvisioningRequest(
            Guid.NewGuid(),
            new UsbPhysicalIdentity(7, "unique-usb-id", "serial-123", 64L * 1024 * 1024 * 1024, "USB", "Test USB", false, false, false),
            @"C:\image\dextor.iso",
            new string('a', 64),
            32L * 1024 * 1024 * 1024,
            true,
            "c2lnbmF0dXJl"));
        var path = Path.Combine(_directory, $"request-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return path;
    }

    [Fact]
    public void TheRequestTheLauncherWroteIsAccepted()
    {
        var path = RequestFile(out var sha256);

        var request = ProvisionerCommand.ReadRequest(path, sha256.ToLowerInvariant(), digestRequired: true);

        request.Device.DiskNumber.Should().Be(7);
        request.SystemImageSignature.Should().Be("c2lnbmF0dXJl");
    }

    [Fact]
    public void ARequestSwappedAfterTheCommandLineWasFixedIsRefused()
    {
        var path = RequestFile(out var sha256);
        // Another disk, written over the request while the Windows prompt is on screen.
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"diskNumber\":7", "\"diskNumber\":3", StringComparison.Ordinal));

        var read = () => ProvisionerCommand.ReadRequest(path, sha256, digestRequired: true);

        read.Should().Throw<InvalidOperationException>().WithMessage("*changed after it was confirmed*");
    }

    [Fact]
    public void ARequestThatIsNotBoundToItsStartIsNeverExecuted()
    {
        var path = RequestFile(out _);

        var read = () => ProvisionerCommand.ReadRequest(path, expectedSha256: null, digestRequired: true);

        read.Should().Throw<InvalidOperationException>().WithMessage("*not bound*");
    }

    [Fact]
    public void AnOversizedRequestIsNotRead()
    {
        var path = RequestFile(out var sha256, new string(' ', ProvisionerCommand.MaxRequestBytes + 1));

        var read = () => ProvisionerCommand.ReadRequest(path, sha256, digestRequired: true);

        read.Should().Throw<InvalidOperationException>().WithMessage("*unexpected size*");
    }

    [Theory]
    [InlineData("dextor-provision-0123456789abcdef-A1B2", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData(@"..\other", false)]
    [InlineData(@"server\pipe\name", false)]
    [InlineData("name with space", false)]
    [InlineData("name/slash", false)]
    public void OnlyAPlainLocalPipeNameIsConnectedTo(string? name, bool valid) =>
        ProvisionerEventPipe.IsValidName(name).Should().Be(valid);

    [Fact]
    public async Task WithoutTheLaunchersPipeNothingIsStarted()
    {
        var path = RequestFile(out var sha256);

        (await ProvisionerEventPipe.ConnectAsync($"dextor-absent-{Guid.NewGuid():N}", TimeSpan.FromMilliseconds(200)))
            .Should().BeNull();
        (await ProvisionerCommand.RunAsync(["--request", path, "--request-sha256", sha256, "--pipe", @"..\bad name", "--execute"]))
            .Should().Be(ProvisionerCommand.NoChannelExitCode);
        (await ProvisionerCommand.RunAsync(["--request", path, "--execute"])).Should().Be(2, "there is no file to fall back to");
    }

    [Fact]
    public async Task EventsReachTheLauncherInOrderAndOnlyTheNewestWaitingProgressIsKept()
    {
        var name = $"dextor-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync();
        var pipe = await ProvisionerEventPipe.ConnectAsync(name, TimeSpan.FromSeconds(10));
        pipe.Should().NotBeNull();
        await connected;
        var requestId = Guid.NewGuid();
        // The launcher reads all the time; nothing the provisioner sends waits for long.
        using var reader = new StreamReader(server, Encoding.UTF8);
        var received = reader.ReadToEndAsync();

        pipe!.Post(new UsbProvisioningEvent(requestId, Journal: new UsbProvisioningJournalEntry(DateTimeOffset.UtcNow, "first", "validated")));
        for (var done = 1; done <= 500; done++)
        {
            pipe.Post(new UsbProvisioningEvent(requestId, Progress: new UsbProvisioningProgress(
                requestId, UsbProvisioningStage.WritingSystemImage, DateTimeOffset.UtcNow, done, 500)));
        }

        pipe.Post(new UsbProvisioningEvent(requestId, Journal: new UsbProvisioningJournalEntry(DateTimeOffset.UtcNow, "second")));
        pipe.Post(new UsbProvisioningEvent(requestId, Result: new UsbProvisioningResult(requestId, UsbProvisioningStatus.Rejected, "done")));
        await pipe.DisposeAsync();

        var events = (await received)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => UsbProvisioningSerializer.DeserializeEvent(line)!)
            .ToList();

        events.Where(message => message.Journal is not null).Select(message => message.Journal!.Text).Should().Equal("first", "second");
        events[^1].Result!.Message.Should().Be("done", "the result is the last thing sent");
        var progress = events.Where(message => message.Progress is not null).Select(message => message.Progress!.BytesDone).ToList();
        progress.Should().BeInAscendingOrder().And.HaveCountLessThanOrEqualTo(500);
        progress.Should().Contain(500, "the last report of a pass always gets through");
    }

    [Fact]
    public async Task ALauncherThatWentAwayDoesNotStopTheProvisioner()
    {
        var name = $"dextor-test-{Guid.NewGuid():N}";
        var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync();
        var pipe = await ProvisionerEventPipe.ConnectAsync(name, TimeSpan.FromSeconds(10));
        await connected;
        await server.DisposeAsync();
        var requestId = Guid.NewGuid();

        var post = () =>
        {
            for (var index = 0; index < 50; index++)
            {
                pipe!.Post(new UsbProvisioningEvent(requestId, Journal: new UsbProvisioningJournalEntry(DateTimeOffset.UtcNow, "line")));
            }
        };

        post.Should().NotThrow();
        await pipe!.DisposeAsync();
    }
}
