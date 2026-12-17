using System.Diagnostics;
using System.Security.Cryptography;
using DexTor.Contracts;
using DexTor.Qemu;
using DexTor.Release;
using DexTor.SessionHost;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// Before every start the image must be the one a release statement signed by the release key
/// describes - size, SHA-256 and SHA-512 of its own bytes; what <c>device.json</c> on the stick
/// says about it decides nothing.
/// </summary>
public sealed class SystemImageTrustTests : IDisposable
{
    private const string ImageRelativePath = @"DEXTOR\system\slot-a\system.img";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-image-trust-" + Guid.NewGuid().ToString("N"));
    private readonly string _usb;
    private readonly string _cache;
    private readonly string _image;
    private readonly TestReleaseKey _key = new();
    private readonly byte[] _genuine = "DexTor OS release image"u8.ToArray();

    public SystemImageTrustTests()
    {
        _usb = Path.Combine(_root, "usb");
        _cache = Path.Combine(_root, "cache");
        _image = Path.Combine(_usb, ImageRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_image)!);
        Directory.CreateDirectory(_cache);
        File.WriteAllBytes(_image, _genuine);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string StatementPath => _image + SystemImageTrust.StatementSuffix;

    private string SignaturePath => _image + SystemImageTrust.SignatureSuffix;

    private SystemImageTrust Trust(ISystemImageSignatureSource? published = null, TestReleaseKey? key = null) =>
        new((key ?? _key).Public, () => _cache, published);

    /// <summary>The request as the launcher builds it: the hash is whatever device.json claims.</summary>
    private SessionStartRequest Request(string claimedSha256) =>
        new(Guid.NewGuid(), _image, _image, Path.Combine(_usb, "DEXTOR", "storage", "data.img"), claimedSha256, 4096, 2);

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>Puts a statement and its signature beside the stick's image, as creation does.</summary>
    private void OnStick(SignedStatement signed)
    {
        File.WriteAllBytes(StatementPath, signed.Statement);
        File.WriteAllBytes(SignaturePath, signed.SignatureFile);
    }

    /// <summary>Keeps a pair in this computer's cache under the name a download gives it.</summary>
    private void InCache(string imageName, SignedStatement signed)
    {
        var image = Path.Combine(_cache, imageName);
        File.WriteAllBytes(SystemImageTrust.HostStatementPathFor(image), signed.Statement);
        File.WriteAllBytes(SystemImageTrust.HostSignaturePathFor(image), signed.SignatureFile);
    }

    private static PublishedSignature Published(SignedStatement signed) =>
        new(PublishedSignatureStatus.Found, signed.Statement, signed.SignatureFile);

    /// <summary>Whether the stick now carries the test key's signed statement of the genuine image.</summary>
    private bool StickCarriesAPairThatHolds() =>
        File.Exists(StatementPath)
        && File.Exists(SignaturePath)
        && _key.Public.VerifyStatement(File.ReadAllBytes(StatementPath), File.ReadAllBytes(SignaturePath)) is { } statement
        && statement.Describes(_genuine.Length, SHA256.HashData(_genuine), SHA512.HashData(_genuine));

    private async Task<SystemImageTrustFailure> RefusalAsync(SystemImageTrust trust, string claimedSha256)
    {
        var action = () => trust.ResolveAsync(_usb, Request(claimedSha256), CancellationToken.None);
        return (await action.Should().ThrowAsync<SystemImageTrustException>()).Which.Failure;
    }

    [Fact]
    public async Task AStickWithItsSignedStatementStartsFromItsOwnImage()
    {
        OnStick(_key.SignImage(_genuine));

        using var trusted = await Trust().ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None);

        trusted.Image.Path.Should().Be(_image);
        trusted.Image.Location.Should().Be(SystemImageLocation.UsbFallback);
        trusted.SignatureOrigin.Should().Be(SystemImageSignatureOrigin.Usb);
        trusted.Sha256.Should().Be(Sha256Hex(_genuine).ToLowerInvariant());
    }

    [Fact]
    public async Task TheVerifiedImageCannotBeReplacedWhileItIsHeldForQemu()
    {
        OnStick(_key.SignImage(_genuine));

        using (await Trust().ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None))
        {
            var swap = () => File.WriteAllBytes(_image, "tampered"u8.ToArray());
            var delete = () => File.Delete(_image);

            swap.Should().Throw<IOException>();
            delete.Should().Throw<IOException>();
        }

        File.ReadAllBytes(_image).Should().Equal(_genuine);
    }

    [Fact]
    public async Task ATamperedImageIsRefused()
    {
        OnStick(_key.SignImage(_genuine));
        File.WriteAllBytes(_image, "DexTor OS release imagE"u8.ToArray());

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.ImageMismatch);
    }

    [Fact]
    public async Task ATamperedImageWithItsHashRewrittenInDeviceJsonIsRefused()
    {
        // The audit's attack: image and recorded hash replaced together. The hash matches,
        // which is all that used to be asked.
        OnStick(_key.SignImage(_genuine));
        var tampered = "an image that asks for the storage password"u8.ToArray();
        File.WriteAllBytes(_image, tampered);

        (await RefusalAsync(Trust(), Sha256Hex(tampered))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Fact]
    public async Task DeletingTheSignatureDoesNotFallBackToTrustingDeviceJson()
    {
        var tampered = "an image that asks for the storage password"u8.ToArray();
        File.WriteAllBytes(_image, tampered);

        // No signature anywhere and no network: refused, never started on the hash alone.
        (await RefusalAsync(Trust(), Sha256Hex(tampered))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
        File.Exists(SignaturePath).Should().BeFalse();
    }

    [Fact]
    public async Task AnOldSystemImgSigAloneDoesNotLetAStickStart()
    {
        // A stick made before the release statement: its signature file of the retired scheme
        // is not read, and not deleted either. The stick is one without a signature.
        var old = _image + ".sig";
        File.WriteAllBytes(old, RandomNumberGenerator.GetBytes(72));

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
        File.Exists(old).Should().BeTrue("it is ignored, not cleaned up");
    }

    [Fact]
    public async Task AStatementOfAnotherImageIsRefused()
    {
        OnStick(_key.SignImage("another DexTor OS release"u8.ToArray()));

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Fact]
    public async Task AStatementEditedOnTheStickIsRefused()
    {
        // The other image's statement, with this image's digests written in: the signature no
        // longer covers the bytes.
        var other = _key.SignImage("another DexTor OS release"u8.ToArray());
        var edited = TestReleaseKey.StatementFor(_genuine).ToCanonicalBytes();
        OnStick(other with { Statement = edited });

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("sha512")]
    public async Task ASignedStatementWithTheRightSha256ButAnotherSizeOrSha512IsRefused(string wrong)
    {
        // The SHA-256 is the image's - it is how the copy is found - but the release key's
        // statement must state all three.
        var actual = TestReleaseKey.StatementFor(_genuine);
        var statement = wrong == "size"
            ? actual with { Size = actual.Size + 1 }
            : actual with { Sha512 = Convert.ToHexStringLower(SHA512.HashData("something else"u8)) };
        var bytes = statement.ToCanonicalBytes();
        OnStick(new SignedStatement(bytes, _key.SignStatementBytes(bytes), statement));

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Fact]
    public async Task ASignatureWithoutItsStatementIsRefused()
    {
        File.WriteAllBytes(SignaturePath, _key.SignImage(_genuine).SignatureFile);

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Fact]
    public async Task AStatementWithoutItsSignatureIsNoSignature()
    {
        File.WriteAllBytes(StatementPath, _key.SignImage(_genuine).Statement);

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
    }

    [Fact]
    public async Task AStatementSignedWithAnotherKeyIsRefused()
    {
        var attacker = new TestReleaseKey("Attacker");
        var tampered = "an image that asks for the storage password"u8.ToArray();
        File.WriteAllBytes(_image, tampered);
        OnStick(attacker.SignImage(tampered));

        (await RefusalAsync(Trust(), Sha256Hex(tampered))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(ImageSigningKey.SignatureFileBytes + 1)]
    [InlineData(64 * 1024)]
    public async Task AnEmptyOrOversizedSignatureFileIsRefused(int length)
    {
        var signed = _key.SignImage(_genuine);
        var signature = new byte[length];
        signed.SignatureFile.AsSpan(0, Math.Min(length, signed.SignatureFile.Length)).CopyTo(signature);
        OnStick(signed with { SignatureFile = signature });

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Fact]
    public async Task AStickWithoutItsSignatureGetsItFromThisComputersCache()
    {
        // What a download keeps: image.iso.statement.json and its .dxsig beside the image, also
        // after the image itself was replaced by a newer one.
        InCache("DextorOS_1.1.45.iso", _key.SignImage(_genuine, "DextorOS_1.1.45.iso", "1.1.45"));
        InCache("DextorOS_1.1.46.iso", _key.SignImage("a newer release"u8.ToArray(), "DextorOS_1.1.46.iso", "1.1.46"));

        using (var trusted = await Trust().ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None))
        {
            trusted.SignatureOrigin.Should().Be(SystemImageSignatureOrigin.HostCache);
        }

        // Written to the stick, so the next start - on any computer, offline - needs nothing else.
        StickCarriesAPairThatHolds().Should().BeTrue();
        var elsewhere = new SystemImageTrust(_key.Public, () => Path.Combine(_root, "no-cache"), published: null);
        using var again = await elsewhere.ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None);
        again.SignatureOrigin.Should().Be(SystemImageSignatureOrigin.Usb);
    }

    [Fact]
    public async Task AKeptPairThatDoesNotDescribeTheImageIsNotUsed()
    {
        // The right SHA-256, a wrong SHA-512, signed: not a statement of this image.
        var statement = TestReleaseKey.StatementFor(_genuine) with { Sha512 = new string('0', 128) };
        var bytes = statement.ToCanonicalBytes();
        InCache("DextorOS_1.1.45.iso", new SignedStatement(bytes, _key.SignStatementBytes(bytes), statement));

        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
        File.Exists(StatementPath).Should().BeFalse();
    }

    [Fact]
    public async Task AStickThatLostItsSignatureGetsItBackFromTheSite()
    {
        var site = new StubSignatureSource(Published(_key.SignImage(_genuine)));

        using (var trusted = await Trust(site).ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None))
        {
            trusted.SignatureOrigin.Should().Be(SystemImageSignatureOrigin.Published);
        }

        site.Asked.Should().Equal(Sha256Hex(_genuine).ToLowerInvariant());
        StickCarriesAPairThatHolds().Should().BeTrue();
    }

    [Fact]
    public async Task TheSiteIsNotAskedWhenTheStickAlreadyCarriesItsSignature()
    {
        OnStick(_key.SignImage(_genuine));
        var site = new StubSignatureSource(new PublishedSignature(PublishedSignatureStatus.Unreachable));

        using var trusted = await Trust(site).ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None);

        site.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task WhatTheSiteSendsIsCheckedAgainstTheReleaseKeyLikeAnyOtherSignature()
    {
        // The site is where the pair comes from, not what is trusted: a statement signed with
        // another key, served from dextoros.com, starts nothing and is not stored.
        var attacker = new TestReleaseKey("Attacker");
        var site = new StubSignatureSource(Published(attacker.SignImage(_genuine)));

        (await RefusalAsync(Trust(site), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureNotPublished);
        File.Exists(SignaturePath).Should().BeFalse();
        File.Exists(StatementPath).Should().BeFalse();
    }

    [Fact]
    public async Task AStickWithoutASignatureOfflineIsRefusedAndSaysTheNetworkIsNeeded()
    {
        var offline = new StubSignatureSource(new PublishedSignature(PublishedSignatureStatus.Unreachable));
        var failing = new StubSignatureSource(new HttpRequestException("no route"));

        (await RefusalAsync(Trust(offline), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
        (await RefusalAsync(Trust(failing), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
        (await RefusalAsync(Trust(), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
    }

    [Fact]
    public async Task AStickFromAnOlderLauncherIsRefusedAndToldToBeCreatedAgain()
    {
        // No signature on the stick or in the cache, and the site has it only for the
        // current release: sticks made before the check are not migrated.
        var site = new StubSignatureSource(new PublishedSignature(PublishedSignatureStatus.NotPublished));

        (await RefusalAsync(Trust(site), Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureNotPublished);
        File.Exists(SignaturePath).Should().BeFalse();

        var english = new DexTor.Application.Localizer("en");
        foreach (var failure in new[] { SystemImageTrustFailure.SignatureNotPublished, SystemImageTrustFailure.SignatureMissingOffline })
        {
            var detail = english.T(LauncherWizardWindow.ImageTrustFailureKeys(failure).DetailKey);
            detail.Should().ContainEquivalentOf("create the DexTor USB again with this version", "the way out is a new drive, made by this launcher");
            detail.Should().NotContain("newer DexTor Launcher", "no later launcher will fetch a signature for this drive");
        }
    }

    [Fact]
    public async Task TheCopyInThisComputersCacheIsUsedWhenItIsTheSticksImage()
    {
        OnStick(_key.SignImage(_genuine));
        File.WriteAllBytes(Path.Combine(_cache, "stale.iso"), "an older release"u8.ToArray());
        var cached = Path.Combine(_cache, "DextorOS_1.1.45.iso");
        File.WriteAllBytes(cached, _genuine);
        // The stick's own copy is not read then, so it may even be damaged.
        File.WriteAllBytes(_image, "damaged on the stick"u8.ToArray());

        using var trusted = await Trust().ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None);

        trusted.Image.Path.Should().Be(cached);
        trusted.Image.Location.Should().Be(SystemImageLocation.TemporaryCache);
    }

    [Fact]
    public async Task ACachedCopyIsNotStartedWithoutASignatureEither()
    {
        // device.json pointed at something lying in the cache: a matching hash is not enough there either.
        var planted = "not a release at all"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_cache, "planted.iso"), planted);

        (await RefusalAsync(Trust(), Sha256Hex(planted))).Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
    }

    [Fact]
    public async Task AnImageFolderThatIsALinkIsNeitherReadNorWrittenThrough()
    {
        // A junction where the image's folder should be: nothing below it is read or written.
        var outside = Path.Combine(_root, "host-folder");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "system.img"), _genuine);
        Directory.Delete(Path.GetDirectoryName(_image)!, recursive: true);
        CreateJunction(Path.GetDirectoryName(_image)!, outside);
        InCache("DextorOS_1.1.45.iso", _key.SignImage(_genuine));
        try
        {
            var action = () => Trust().ResolveAsync(_usb, Request(Sha256Hex(_genuine)), CancellationToken.None);

            await action.Should().ThrowAsync<VmPrelaunchException>();
            Directory.EnumerateFiles(outside).Should().Equal([Path.Combine(outside, "system.img")], "nothing is written into a folder of the computer");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(_image)!);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    public async Task ARequestWithoutAUsableHashIsRefused(string claimed)
    {
        var action = () => Trust().ResolveAsync(_usb, Request(claimed), CancellationToken.None);

        await action.Should().ThrowAsync<VmPrelaunchException>();
    }

    [Fact]
    public void CreationPutsTheKeptSignatureOnTheStick()
    {
        InCache("DextorOS_1.1.45.iso", _key.SignImage(_genuine));
        var created = new CreatorActionService.CreateUsbResult(
            true,
            _usb,
            new DexTor.Creator.CreatorTransaction(DexTor.Creator.CreatorStep.Complete),
            UsbSystemImagePath: _image,
            SystemImageSha256: Sha256Hex(_genuine));

        Program.InstallImageSignature(created, Trust()).Should().BeTrue();

        StickCarriesAPairThatHolds().Should().BeTrue();
    }

    [Fact]
    public void CreationWithoutAKeptSignatureLeavesTheStickForItsFirstStart()
    {
        var created = new CreatorActionService.CreateUsbResult(
            true,
            _usb,
            new DexTor.Creator.CreatorTransaction(DexTor.Creator.CreatorStep.Complete),
            UsbSystemImagePath: _image,
            SystemImageSha256: Sha256Hex(_genuine));

        Program.InstallImageSignature(created, Trust()).Should().BeFalse();
        File.Exists(SignaturePath).Should().BeFalse();
    }

    [Fact]
    public async Task TheReleaseKeyIsWhatTheProductTrusts()
    {
        // Signed with the test key: the product's own trust - the compiled-in release key -
        // does not accept it.
        OnStick(_key.SignImage(_genuine));
        var product = new SystemImageTrust(DexTor.Release.ImageSigningKey.Release, () => _cache, published: null);

        (await RefusalAsync(product, Sha256Hex(_genuine))).Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Theory]
    [InlineData(SystemImageTrustFailure.ImageMismatch)]
    [InlineData(SystemImageTrustFailure.SignatureInvalid)]
    [InlineData(SystemImageTrustFailure.SignatureMissingOffline)]
    [InlineData(SystemImageTrustFailure.SignatureNotPublished)]
    public void EveryRefusalHasItsOwnTextInEveryLanguageOfTheWizard(SystemImageTrustFailure failure)
    {
        var (titleKey, detailKey) = LauncherWizardWindow.ImageTrustFailureKeys(failure);

        foreach (var language in DexTor.Application.LocaleCatalog.SupportedLanguages)
        {
            var localizer = new DexTor.Application.Localizer(language);
            localizer.T(titleKey).Should().NotBe(titleKey, $"{language} has a text for {titleKey}");
            localizer.T(detailKey).Should().NotBe(detailKey, $"{language} has a text for {detailKey}");
            localizer.T(detailKey).Should().NotContain("BIOS", "an image that failed verification is not a virtualization problem");
        }

        if (failure != SystemImageTrustFailure.ImageMismatch)
        {
            LauncherWizardWindow.ImageTrustFailureKeys(failure).DetailKey
                .Should().NotBe(LauncherWizardWindow.ImageTrustFailureKeys(SystemImageTrustFailure.ImageMismatch).DetailKey);
        }
    }

    [Fact]
    public void TheRefusalIsFoundInsideTheErrorAStartReports()
    {
        var refusal = new SystemImageTrustException(SystemImageTrustFailure.SignatureInvalid, "refused");
        var reported = new InvalidOperationException("refused", refusal);

        LauncherWizardWindow.ImageTrustFailureOf(reported).Should().Be(SystemImageTrustFailure.SignatureInvalid);
        LauncherWizardWindow.ImageTrustFailureOf(new InvalidOperationException("QEMU exited")).Should().BeNull();
    }

    private static void CreateJunction(string link, string target)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(link);
        startInfo.ArgumentList.Add(target);
        using var process = Process.Start(startInfo)!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0, process.StandardError.ReadToEnd());
    }

    private sealed class StubSignatureSource : ISystemImageSignatureSource
    {
        private readonly PublishedSignature? _answer;
        private readonly Exception? _failure;

        public StubSignatureSource(PublishedSignature answer) => _answer = answer;

        public StubSignatureSource(Exception failure) => _failure = failure;

        public List<string> Asked { get; } = [];

        public Task<PublishedSignature> FetchAsync(string sha256Hex, CancellationToken cancellationToken)
        {
            Asked.Add(sha256Hex);
            return _failure is null ? Task.FromResult(_answer!) : Task.FromException<PublishedSignature>(_failure);
        }
    }
}
