using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace DexTor.Contracts.Tests;

/// <summary>The unpacked QEMU runtime is checked by hash, against a list compiled into the launcher.</summary>
public sealed class QemuRuntimePinsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-pins-" + Guid.NewGuid().ToString("N"));

    public QemuRuntimePinsTests() => Directory.CreateDirectory(Path.Combine(_root, "share"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheCompiledInPinsDescribeTheRuntimeTheManifestDownloads()
    {
        var pins = QemuRuntimePins.Default;
        var distribution = QemuRuntimeDistribution.Default;

        // A new QEMU in runtime/qemu-manifest.json without new pins must fail here, not on
        // an operator's computer.
        pins.Version.Should().Be(distribution.Version);
        pins.InstallerSha512.Should().Be(distribution.InstallerSha512);
        pins.Files.Select(file => file.Path).Should().Contain("qemu-system-x86_64.exe").And.OnlyHaveUniqueItems();
        pins.Files.Should().OnlyContain(file => file.Sha256.Length == 64 && file.Size >= 0);
        pins.Files.Should().OnlyContain(file => !file.Path.Contains("..", StringComparison.Ordinal) && !Path.IsPathRooted(file.Path));
    }

    [Fact]
    public void EveryLibraryBesideTheExecutableIsPinned()
    {
        // Verify refuses a DLL it does not know, so the list has to name them all; the
        // firmware QEMU loads for the machine the launcher starts is there as well.
        var paths = QemuRuntimePins.Default.Files.Select(file => file.Path).ToArray();

        paths.Count(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !path.Contains('/')).Should().BeGreaterThan(50);
        paths.Should().Contain(["share/bios-256k.bin", "share/vgabios-virtio.bin", "share/kvmvapic.bin"]);
    }

    [Fact]
    public void ARuntimeWithItsPinnedBytesPasses()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"), Write("libglib-2.0-0.dll", "glib"), Write(@"share\bios.bin", "bios"));

        pins.Verify(_root).Should().BeNull();
    }

    [Fact]
    public void AFileChangedInPlaceAtItsOldLengthIsFound()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"), Write("libglib-2.0-0.dll", "glib"));

        // Size and name are what used to be compared.
        Write("libglib-2.0-0.dll", "evil");

        pins.Verify(_root).Should().Contain("libglib-2.0-0.dll").And.Contain("does not match");
    }

    [Fact]
    public void AMissingOrResizedFileIsFound()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"), Write(@"share\bios.bin", "bios"));

        Write(@"share\bios.bin", "bios-and-more");
        pins.Verify(_root).Should().Contain("share/bios.bin").And.Contain("size");

        File.Delete(Path.Combine(_root, "share", "bios.bin"));
        pins.Verify(_root).Should().Contain("share/bios.bin").And.Contain("missing");
    }

    [Fact]
    public void ALibraryPlantedBesideTheExecutableIsRefused()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"), Write("libglib-2.0-0.dll", "glib"));

        // Windows loads a DLL from the executable's own folder before anywhere else.
        Write("version.dll", "planted");

        pins.Verify(_root).Should().Contain("version.dll");
    }

    [Fact]
    public void APreparedPayloadNamedByTheEnvironmentIsExactlyThePinnedRuntime()
    {
        // Opt-in, like the real-QEMU tests: set DEXTOR_QEMU_PAYLOAD to the output of
        // scripts/prepare-qemu-payload.ps1 to check the compiled-in pins against real files.
        var payload = Environment.GetEnvironmentVariable("DEXTOR_QEMU_PAYLOAD");
        if (string.IsNullOrWhiteSpace(payload) || !Directory.Exists(payload)) return;

        QemuRuntimePins.Default.Verify(payload).Should().BeNull();
    }

    [Fact]
    public void TheLaunchersOwnMarkerFilesAreNotTakenForStrangers()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"));
        Write(".dextor-runtime.sha512", "marker");
        Write(".dextor-runtime-files.json", "[]");
        Write("qemu-runtime-files.json", "{}");

        pins.Verify(_root).Should().BeNull();
    }

    [Theory]
    // A second program, a QEMU configuration file, and the folders GLib, GStreamer and GTK
    // load every module from: none of them is a DLL beside the executable.
    [InlineData("qemu-img.exe")]
    [InlineData("etc/qemu/qemu.conf")]
    [InlineData("lib/gio/modules/libgiognutls.dll")]
    [InlineData("lib/gstreamer-1.0/libgstcoreelements.dll")]
    [InlineData("share/extra.rom")]
    [InlineData("share/qemu-runtime-files.json")]
    public void AnyFileTheListDoesNotNameIsRefusedWhereverItLies(string planted)
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"), Write("share/bios.bin", "bios"));
        Write(planted, "planted");

        pins.Verify(_root).Should().Contain(planted).And.Contain("does not know");
    }

    [Fact]
    public void AHiddenFileIsFoundToo()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"));
        var hidden = Path.Combine(_root, "version.dll");
        File.WriteAllText(hidden, "planted");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);

        pins.Verify(_root).Should().Contain("version.dll");
        File.SetAttributes(hidden, FileAttributes.Normal);
    }

    [Fact]
    public void RemovingWhatIsNotPinnedLeavesExactlyThePinnedRuntime()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"), Write("share/bios.bin", "bios"));
        Write(".dextor-runtime.sha512", "marker");
        Write("qemu-img.exe", "another tool");
        Write("share/doc/index.html", "documentation");
        File.SetAttributes(Path.Combine(_root, "qemu-img.exe"), FileAttributes.ReadOnly);

        pins.RemoveUnpinned(_root).Should().BeTrue();

        pins.Verify(_root).Should().BeNull();
        File.Exists(Path.Combine(_root, "qemu-img.exe")).Should().BeFalse();
        File.Exists(Path.Combine(_root, "share", "doc", "index.html")).Should().BeFalse();
        File.Exists(Path.Combine(_root, ".dextor-runtime.sha512")).Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "share", "bios.bin")).Should().Be("bios");
        pins.RemoveUnpinned(_root).Should().BeFalse("nothing is left to remove");
    }

    [Fact]
    public void AJunctionInsideTheRuntimeIsRefusedAndRemovedWithoutTouchingWhatItLeadsTo()
    {
        var pins = PinsFor(Write("qemu-system-x86_64.exe", "qemu"));
        var outside = Directory.CreateTempSubdirectory("dextor-pins-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "keep.txt"), "not the runtime's");
            var link = Path.Combine(_root, "lib");
            // A junction needs no privilege, unlike a symbolic link.
            if (!TryCreateJunction(link, outside)) return;

            pins.Verify(_root).Should().Contain("link").And.Contain("lib");
            pins.RemoveUnpinned(_root).Should().BeTrue();

            Directory.Exists(link).Should().BeFalse();
            File.Exists(Path.Combine(outside, "keep.txt")).Should().BeTrue("only the link is removed");
            pins.Verify(_root).Should().BeNull();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    private static bool TryCreateJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        process!.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }

    [Fact]
    public void AMissingFolderIsAFailureNotAnException()
    {
        PinsFor(Write("qemu-system-x86_64.exe", "qemu")).Verify(Path.Combine(_root, "absent")).Should().NotBeNull();
    }

    [Theory]
    [InlineData(@"..\outside.dll")]
    [InlineData(@"C:\Windows\system32\kernel32.dll")]
    [InlineData("share/../../outside.bin")]
    [InlineData("qemu-system-x86_64.exe:stream")]
    public void APinListNamingAPathOutsideTheRuntimeIsNotAccepted(string path)
    {
        var json = JsonSerializer.Serialize(new
        {
            version = "1.0.0",
            installerSha512 = new string('a', 128),
            files = new object[]
            {
                new { path = "qemu-system-x86_64.exe", size = 1, sha256 = new string('b', 64) },
                new { path, size = 1, sha256 = new string('c', 64) }
            }
        });

        var action = () => QemuRuntimePins.Parse(json);

        action.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void APinListWithoutTheExecutableOrWithAFileTwiceIsNotAccepted()
    {
        var withoutExecutable = JsonSerializer.Serialize(new
        {
            version = "1.0.0",
            installerSha512 = new string('a', 128),
            files = new[] { new { path = "libglib-2.0-0.dll", size = 1, sha256 = new string('b', 64) } }
        });
        var twice = JsonSerializer.Serialize(new
        {
            version = "1.0.0",
            installerSha512 = new string('a', 128),
            files = new[]
            {
                new { path = "qemu-system-x86_64.exe", size = 1, sha256 = new string('b', 64) },
                new { path = "QEMU-SYSTEM-X86_64.EXE", size = 1, sha256 = new string('c', 64) }
            }
        });

        ((Action)(() => QemuRuntimePins.Parse(withoutExecutable))).Should().Throw<InvalidDataException>();
        ((Action)(() => QemuRuntimePins.Parse(twice))).Should().Throw<InvalidDataException>();
    }

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return relativePath;
    }

    private QemuRuntimePins PinsFor(params string[] relativePaths) =>
        new("1.0.0", new string('a', 128), relativePaths.Select(relativePath =>
        {
            var bytes = File.ReadAllBytes(Path.Combine(_root, relativePath));
            return new QemuRuntimePinnedFile(relativePath.Replace('\\', '/'), bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }).ToArray());
}
