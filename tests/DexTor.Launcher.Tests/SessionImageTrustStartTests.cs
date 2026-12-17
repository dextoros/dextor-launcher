using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DexTor.Qemu;
using DexTor.SessionHost;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The whole start, through the production launch path with the stand-in QEMU: an image
/// without the release signature - or a storage image that is a link - never reaches QEMU.
/// </summary>
public sealed class SessionImageTrustStartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-trust-start-" + Guid.NewGuid().ToString("N"));
    private readonly string _usb;
    private readonly string _runtime;
    private readonly string _manifest;
    private readonly string _journal;
    private readonly string _systemImage;
    private readonly string _dataImage;
    private readonly QemuStandIn _standIn;
    private readonly SessionTrust _trust;

    public SessionImageTrustStartTests()
    {
        _usb = Path.Combine(_root, "usb");
        _runtime = Path.Combine(_root, "runtime");
        _journal = Path.Combine(_root, "session.json");
        _manifest = Path.Combine(_runtime, "qemu-manifest.json");
        _systemImage = CreateUsbFile(@"DEXTOR\system\slot-a\system.img", "dextor-system-image");
        _dataImage = CreateUsbFile(@"DEXTOR\storage\data.img", new string('0', 4096));
        WriteMetadata(File.ReadAllBytes(_systemImage));
        _standIn = QemuStandIn.Install(_runtime, _manifest);
        _trust = FixtureTrust.SignStick(_usb);
    }

    public void Dispose()
    {
        var storage = Path.Combine(_usb, "DEXTOR", "storage");
        if (Directory.Exists(storage) && (File.GetAttributes(storage) & FileAttributes.ReparsePoint) != 0) Directory.Delete(storage);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A stand-in still closing; the temporary folder is left to Windows.
        }
    }

    private SessionHostService CreateService() => new(null, _runtime, _manifest, _journal, null, trust: _trust);

    private async Task<SystemImageTrustException> RefusedStartAsync()
    {
        await using var service = CreateService();
        var action = () => service.StartAsync(_usb);
        var failure = (await action.Should().ThrowAsync<InvalidOperationException>()).Which;
        File.Exists(_standIn.StartedPath).Should().BeFalse("QEMU is never started with an image that was refused");
        service.State.Should().NotBe(SessionState.Running);
        return failure.InnerException.Should().BeOfType<SystemImageTrustException>().Which;
    }

    [Fact]
    public async Task ASignedStickStartsAndItsFilesAreFreeAgainOnceQemuHasThem()
    {
        await using var service = CreateService();

        await service.StartAsync(_usb);

        service.State.Should().Be(SessionState.Running);
        // The launcher's own holds end with the start: nothing of it keeps the stick busy.
        using (new FileStream(_dataImage, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        using (new FileStream(_systemImage, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
    }

    [Fact]
    public async Task AnImageReplacedTogetherWithItsHashInDeviceJsonIsNotStarted()
    {
        var tampered = "an image that asks for the storage password"u8.ToArray();
        File.WriteAllBytes(_systemImage, tampered);
        WriteMetadata(tampered);

        (await RefusedStartAsync()).Failure.Should().Be(SystemImageTrustFailure.SignatureInvalid);
    }

    [Fact]
    public async Task AnImageReplacedWithItsSignatureDeletedIsNotStartedEither()
    {
        var tampered = "an image that asks for the storage password"u8.ToArray();
        File.WriteAllBytes(_systemImage, tampered);
        WriteMetadata(tampered);
        File.Delete(_systemImage + SystemImageTrust.SignatureSuffix);

        (await RefusedStartAsync()).Failure.Should().Be(SystemImageTrustFailure.SignatureMissingOffline);
    }

    [Fact]
    public async Task AChangedImageIsNotStarted()
    {
        File.WriteAllText(_systemImage, "dextor-system-imagE");

        (await RefusedStartAsync()).Failure.Should().Be(SystemImageTrustFailure.ImageMismatch);
    }

    [Fact]
    public async Task AStorageImageThatIsALinkToAFolderOfTheComputerIsNeverHandedToQemu()
    {
        var host = Path.Combine(_root, "host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "data.img"), "a file of this computer");
        Directory.Delete(Path.Combine(_usb, "DEXTOR", "storage"), recursive: true);
        CreateJunction(Path.Combine(_usb, "DEXTOR", "storage"), host);
        await using var service = CreateService();

        var start = () => service.StartAsync(_usb);
        var eject = () => service.EjectAsync(_usb);

        (await start.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not an ordinary file*");
        await eject.Should().ThrowAsync<VmPrelaunchException>();
        File.Exists(_standIn.StartedPath).Should().BeFalse();
        File.ReadAllText(Path.Combine(host, "data.img")).Should().Be("a file of this computer");
    }

    [Fact]
    public void TheRequestIsNotBuiltFromALinkedStorageImage()
    {
        var host = Path.Combine(_root, "host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "data.img"), "a file of this computer");
        Directory.Delete(Path.Combine(_usb, "DEXTOR", "storage"), recursive: true);
        CreateJunction(Path.Combine(_usb, "DEXTOR", "storage"), host);

        var action = () => SessionHostService.BuildStartRequest(_usb);

        action.Should().Throw<VmPrelaunchException>();
    }

    [Fact]
    public async Task TheReadinessCheckRefusesALinkedStorageImageBeforeItWritesToIt()
    {
        // The one-time pass for older sticks opens data.img for writing; a stick without the
        // mark and with a link in place of the folder would have had a host file rewritten.
        var host = Path.Combine(_root, "host");
        Directory.CreateDirectory(host);
        File.WriteAllBytes(Path.Combine(host, "data.img"), new byte[4096]);
        var before = File.GetLastWriteTimeUtc(Path.Combine(host, "data.img"));
        Directory.Delete(Path.Combine(_usb, "DEXTOR", "storage"), recursive: true);
        CreateJunction(Path.Combine(_usb, "DEXTOR", "storage"), host);

        var result = await DexTorUsbReadinessVerifier.VerifyAsync(_usb, verifySystemImageHash: false);

        result.IsReady.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not an ordinary file");
        File.GetLastWriteTimeUtc(Path.Combine(host, "data.img")).Should().Be(before);
    }

    private string CreateUsbFile(string relativePath, string content)
    {
        var path = Path.Combine(_usb, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private void WriteMetadata(byte[] image)
    {
        Directory.CreateDirectory(Path.Combine(_usb, "DEXTOR", "metadata"));
        File.WriteAllText(
            Path.Combine(_usb, "DEXTOR", "metadata", "device.json"),
            JsonSerializer.Serialize(new
            {
                state = "ready",
                format = 3,
                requestId = "aaaabbbb-cccc-dddd-eeee-ffff00001111",
                systemImageSha256 = Convert.ToHexString(SHA256.HashData(image)),
                systemImagePath = @"DEXTOR\system\slot-a\system.img",
                dataImagePath = @"DEXTOR\storage\data.img",
                dataImageSizeBytes = 4096,
                storageState = "storage_not_initialized"
            }));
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
}
