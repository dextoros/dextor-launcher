using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using DexTor.Contracts;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The QEMU runtime is used only when its files hash to the pins compiled into the launcher:
/// after unpacking, and again before every start.
/// </summary>
public sealed class QemuRuntimePinnedPreparationTests : IDisposable
{
    private static readonly byte[] Installer = "test-qemu-installer"u8.ToArray();
    private static readonly string InstallerSha512 = Convert.ToHexStringLower(SHA512.HashData(Installer));

    private static readonly (string Path, string Content)[] Payload =
    [
        ("qemu-system-x86_64.exe", "the emulator"),
        ("libglib-2.0-0.dll", "a library"),
        (@"share\bios-256k.bin", "the firmware")
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "DexTorTests", "PinnedRuntime", Guid.NewGuid().ToString("N"));

    public QemuRuntimePinnedPreparationTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static QemuRuntimePins Pins { get; } = new(
        QemuRuntimePreparationService.Version,
        InstallerSha512,
        Payload.Select(file => new QemuRuntimePinnedFile(
            file.Path.Replace('\\', '/'),
            file.Content.Length,
            Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(file.Content))))).ToArray());

    private static void Unpack(string destination, string? tamperedFile = null)
    {
        foreach (var (path, content) in Payload)
        {
            var full = Path.Combine(destination, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            // The same length as the genuine content, so only a hash tells them apart.
            File.WriteAllText(full, path == tamperedFile ? new string('x', content.Length) : content);
        }
    }

    private QemuRuntimePreparationService Service(Func<string, int> unpack, List<string>? downloads = null, string? bundled = null, bool singleFile = false) =>
        new(
            new HttpClient(new StubHttpHandler(request =>
            {
                downloads?.Add(request.RequestUri!.AbsoluteUri);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer) };
            })),
            (_, destination, _) => Task.FromResult(unpack(destination)),
            "https://example.test/qemu.exe",
            InstallerSha512,
            singleFile ? null : bundled ?? Path.Combine(_root, "no-bundled-runtime"),
            singleFile: singleFile)
        {
            Pins = Pins,
            IsPackaged = () => false
        };

    [Fact]
    public async Task AnUnpackedRuntimeWithThePinnedFilesIsReady()
    {
        var service = Service(destination => { Unpack(destination); return 0; });

        var result = await service.PrepareAsync(_root, null, CancellationToken.None);

        result.IsReady.Should().BeTrue(result.ErrorMessage);
    }

    [Fact]
    public async Task AnUnpackedRuntimeThatIsNotThePinnedOneIsNotInstalled()
    {
        // The installer hashed correctly, yet what landed on disk differs - an unpack that
        // went wrong, or a file replaced while it ran.
        var service = Service(destination => { Unpack(destination, tamperedFile: "libglib-2.0-0.dll"); return 0; });

        var result = await service.PrepareAsync(_root, null, CancellationToken.None);

        result.IsReady.Should().BeFalse();
        result.ErrorMessage.Should().Contain("integrity check").And.Contain("libglib-2.0-0.dll");
        Directory.Exists(result.RuntimePath).Should().BeFalse("a runtime that failed the check is never put in place");
        service.Inspect(_root).IsReady.Should().BeFalse();
    }

    [Fact]
    public async Task ARuntimeFileChangedInPlaceAtItsOldSizeIsFoundBeforeTheNextStartAndTheRuntimeIsUnpackedAgain()
    {
        var unpacks = 0;
        var service = Service(destination => { unpacks++; Unpack(destination); return 0; });
        var runtime = (await service.PrepareAsync(_root, null, CancellationToken.None)).RuntimePath;
        unpacks.Should().Be(1);

        File.WriteAllText(Path.Combine(runtime, "qemu-system-x86_64.exe"), new string('x', "the emulator".Length));
        service.Inspect(_root).IsReady.Should().BeTrue("the file list knows only names and sizes - this is what the audit found");

        var result = await service.PrepareAsync(_root, null, CancellationToken.None);

        result.IsReady.Should().BeTrue(result.ErrorMessage);
        unpacks.Should().Be(2);
        File.ReadAllText(Path.Combine(runtime, "qemu-system-x86_64.exe")).Should().Be("the emulator");
    }

    [Fact]
    public async Task WhatWasPlantedInTheDownloadedRuntimeIsRemovedBeforeTheNextStart()
    {
        var unpacks = 0;
        var service = Service(destination => { unpacks++; Unpack(destination); return 0; });
        var runtime = (await service.PrepareAsync(_root, null, CancellationToken.None)).RuntimePath;

        File.WriteAllText(Path.Combine(runtime, "version.dll"), "planted");
        Directory.CreateDirectory(Path.Combine(runtime, "lib", "gio", "modules"));
        File.WriteAllText(Path.Combine(runtime, "lib", "gio", "modules", "planted.dll"), "planted");
        // The file list is rewritten too by whoever can write the folder.
        QemuRuntimePreparationService.WriteFileList(runtime);
        service.Inspect(_root).IsReady.Should().BeTrue();

        var result = await service.PrepareAsync(_root, null, CancellationToken.None);

        result.IsReady.Should().BeTrue(result.ErrorMessage);
        unpacks.Should().Be(1, "the pinned files are intact; only the strangers go");
        File.Exists(Path.Combine(runtime, "version.dll")).Should().BeFalse();
        File.Exists(Path.Combine(runtime, "lib", "gio", "modules", "planted.dll")).Should().BeFalse();
        Pins.Verify(runtime).Should().BeNull();
        service.Inspect(_root).IsReady.Should().BeTrue("the file list describes the folder as it now is");
    }

    [Fact]
    public async Task OnlyThePinnedFilesAreKeptOfWhatTheInstallerUnpacks()
    {
        var service = Service(destination =>
        {
            Unpack(destination);
            File.WriteAllText(Path.Combine(destination, "qemu-img.exe"), "another tool");
            Directory.CreateDirectory(Path.Combine(destination, "share", "doc"));
            File.WriteAllText(Path.Combine(destination, "share", "doc", "index.html"), "documentation");
            return 0;
        });

        var result = await service.PrepareAsync(_root, null, CancellationToken.None);

        result.IsReady.Should().BeTrue(result.ErrorMessage);
        File.Exists(Path.Combine(result.RuntimePath, "qemu-img.exe")).Should().BeFalse();
        File.Exists(Path.Combine(result.RuntimePath, "share", "doc", "index.html")).Should().BeFalse();
        Pins.Verify(result.RuntimePath).Should().BeNull();
    }

    [Fact]
    public async Task ARuntimeFolderBesideThePortableFileIsNeverUsed()
    {
        // The portable launcher usually lies in Downloads. A complete, even genuine-looking
        // runtime/qemu beside it is somebody else's folder: the single file brings none.
        var downloads = Path.Combine(_root, "Downloads");
        var planted = Path.Combine(downloads, "runtime", "qemu");
        Unpack(planted);
        File.WriteAllText(
            Path.Combine(planted, "qemu-runtime-files.json"),
            JsonSerializer.Serialize(new { schemaVersion = 1, version = QemuRuntimePreparationService.Version }));
        var cache = Path.Combine(_root, "cache");

        QemuRuntimePreparationService.DefaultBundledRuntimePath(downloads, singleFile: true).Should().BeNull();
        QemuRuntimePreparationService.DefaultBundledRuntimePath(downloads, singleFile: false).Should().Be(planted);
        PortableRuntimeManifest.RuntimeRoot(cache, singleFile: true)
            .Should().Be(Path.Combine(cache, $"qemu-{QemuRuntimePreparationService.Version}"));
        PortableRuntimeManifest.RuntimeRoot(cache, singleFile: false).Should().BeNull("a folder build keeps the session host's default");
        File.WriteAllText(Path.Combine(downloads, "runtime", PortableRuntimeManifest.ManifestFileName), "{}");
        PortableRuntimeManifest.Resolve(downloads, cache, singleFile: true)
            .Should().Be(Path.Combine(cache, PortableRuntimeManifest.ManifestFileName), "the manifest beside the file is not the launcher's either");

        var unpacks = 0;
        var service = Service(destination => { unpacks++; Unpack(destination); return 0; }, singleFile: true);
        var result = await service.PrepareAsync(cache, null, CancellationToken.None);

        result.IsReady.Should().BeTrue(result.ErrorMessage);
        result.RuntimePath.Should().StartWith(cache);
        unpacks.Should().Be(1);
    }

    [Fact]
    public async Task ADamagedRuntimeThatCameWithTheLauncherIsReportedAndNothingIsDownloadedInItsPlace()
    {
        var bundled = Path.Combine(_root, "bundled");
        Unpack(bundled, tamperedFile: "qemu-system-x86_64.exe");
        File.WriteAllText(
            Path.Combine(bundled, "qemu-runtime-files.json"),
            JsonSerializer.Serialize(new { schemaVersion = 1, version = QemuRuntimePreparationService.Version }));
        var downloads = new List<string>();
        var service = Service(_ => 0, downloads, bundled);

        var result = await service.PrepareAsync(Path.Combine(_root, "cache"), null, CancellationToken.None);

        result.IsReady.Should().BeFalse();
        result.ErrorMessage.Should().Contain("damaged").And.Contain("qemu-system-x86_64.exe");
        downloads.Should().BeEmpty();
    }

    [Fact]
    public void TheProductPinsTheRuntimeItDownloads()
    {
        // No test seam is in the way by default: the launcher's own service carries the
        // compiled-in pins for the pinned installer.
        new QemuRuntimePreparationService().Pins.Should().BeSameAs(QemuRuntimePins.Default);
        QemuRuntimePins.Default.InstallerSha512.Should().Be(QemuRuntimePreparationService.InstallerSha512);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
