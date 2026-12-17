using System.Security.Cryptography;
using System.Text.Json;
using DexTor.Contracts;
using FluentAssertions;
using Xunit;

namespace DexTor.Qemu.Tests;

public sealed class VmPrelaunchGateTests : IDisposable
{
    private static readonly string[] RuntimeFiles = ["qemu-system-x86_64.exe", "OVMF.fd", "edk2-x64"];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-qemu-tests-" + Guid.NewGuid().ToString("N"));

    public VmPrelaunchGateTests()
    {
        Directory.CreateDirectory(_root);
    }

    // Which copy of the system image is started - the cached one, the stick's, or none - is
    // covered where it is now decided: DexTor.Launcher.Tests/SystemImageTrustTests.cs.

    [Fact]
    public void ValidateRuntimeWithPinsRefusesAFileChangedInPlace()
    {
        var runtime = Path.Combine(_root, "runtime");
        Directory.CreateDirectory(Path.Combine(runtime, "share"));
        var executable = Path.Combine(runtime, "qemu-system-x86_64.exe");
        File.WriteAllText(executable, "qemu");
        File.WriteAllText(Path.Combine(runtime, "share", "bios.bin"), "bios");
        // Beside the runtime, as the launcher keeps it: the runtime folder holds the pinned files only.
        var manifest = Path.Combine(_root, "qemu-manifest.json");
        File.WriteAllText(manifest, """{"runtime":{"files":["qemu-system-x86_64.exe","share"]}}""");
        var pins = new QemuRuntimePins("1.0.0", new string('a', 128),
        [
            new QemuRuntimePinnedFile("qemu-system-x86_64.exe", 4, Sha256(executable).ToLowerInvariant()),
            new QemuRuntimePinnedFile("share/bios.bin", 4, Sha256(Path.Combine(runtime, "share", "bios.bin")).ToLowerInvariant())
        ]);

        VmPrelaunchGate.ValidateRuntime(runtime, manifest, pins).Should().Be(Path.GetFullPath(executable));

        // The same length, other bytes: what a size check alone lets through.
        File.WriteAllText(executable, "evil");
        VmPrelaunchGate.ValidateRuntime(runtime, manifest).Should().Be(Path.GetFullPath(executable), "the layout is unchanged");
        var action = () => VmPrelaunchGate.ValidateRuntime(runtime, manifest, pins);
        action.Should().Throw<VmPrelaunchException>().WithMessage("*qemu-system-x86_64.exe*");
    }

    [Fact]
    public void AcquireDataImageLeasePreventsASecondWriter()
    {
        var dataImage = WriteFile("data.img", "persistent-data");

        using var lease = VmPrelaunchGate.AcquireDataImageLease(dataImage);
        var action = () => VmPrelaunchGate.AcquireDataImageLease(dataImage);

        action.Should().Throw<VmPrelaunchException>();
    }

    [Fact]
    public void ValidateRuntimeAcceptsOnlyACompleteContainedBundle()
    {
        var runtime = Path.Combine(_root, "runtime");
        Directory.CreateDirectory(Path.Combine(runtime, "edk2-x64"));
        File.WriteAllBytes(Path.Combine(runtime, "qemu-system-x86_64.exe"), []);
        File.WriteAllBytes(Path.Combine(runtime, "OVMF.fd"), []);
        var manifest = Path.Combine(runtime, "qemu-manifest.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new
        {
            runtime = new { files = RuntimeFiles }
        }));

        var executable = VmPrelaunchGate.ValidateRuntime(runtime, manifest);

        executable.Should().Be(Path.Combine(Path.GetFullPath(runtime), "qemu-system-x86_64.exe"));
    }

    [Fact]
    public void ValidateRuntimeAcceptsGeneratedInstallerPayloadManifest()
    {
        var runtime = Path.Combine(_root, "runtime");
        Directory.CreateDirectory(Path.Combine(runtime, "share"));
        File.WriteAllBytes(Path.Combine(runtime, "qemu-system-x86_64.exe"), []);
        File.WriteAllBytes(Path.Combine(runtime, "dependency.dll"), []);
        var manifest = Path.Combine(runtime, "qemu-runtime-files.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            version = "11.1.0",
            files = new[]
            {
                new { path = "qemu-system-x86_64.exe" },
                new { path = "dependency.dll" }
            }
        }));

        var executable = VmPrelaunchGate.ValidateRuntime(runtime, manifest);

        executable.Should().Be(Path.Combine(Path.GetFullPath(runtime), "qemu-system-x86_64.exe"));
    }

    [Fact]
    public void ValidateRuntimeRejectsPathsOutsideBundle()
    {
        var runtime = Path.Combine(_root, "runtime");
        Directory.CreateDirectory(runtime);
        var manifest = Path.Combine(runtime, "qemu-manifest.json");
        File.WriteAllText(manifest, "{\"runtime\":{\"files\":[\"..\\\\outside.exe\"]}}");

        var action = () => VmPrelaunchGate.ValidateRuntime(runtime, manifest);

        action.Should().Throw<VmPrelaunchException>();
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private string WriteFile(string name, string contents)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, contents);
        return path;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
