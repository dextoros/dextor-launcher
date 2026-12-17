using System.Diagnostics;
using FluentAssertions;
using Xunit;

namespace DexTor.Qemu.Tests;

/// <summary>
/// A path named by the stick's own metadata is opened only when it is an ordinary file on
/// the stick: never through a link to a file of the computer.
/// </summary>
public sealed class UsbPathGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-guard-" + Guid.NewGuid().ToString("N"));
    private readonly string _usb;
    private readonly string _host;

    public UsbPathGuardTests()
    {
        _usb = Path.Combine(_root, "usb");
        _host = Path.Combine(_root, "host");
        Directory.CreateDirectory(Path.Combine(_usb, "DEXTOR", "storage"));
        Directory.CreateDirectory(_host);
        File.WriteAllText(Path.Combine(_usb, "DEXTOR", "storage", "data.img"), "stick-storage");
        File.WriteAllText(Path.Combine(_host, "data.img"), "host-file");
    }

    public void Dispose()
    {
        // Links first, as links: deleting through one would empty its target.
        foreach (var entry in Directory.EnumerateFileSystemEntries(_usb, "*", SearchOption.AllDirectories).Reverse().ToArray())
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry);
            else File.Delete(entry);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AnOrdinaryFileOnTheStickResolvesToItsPath()
    {
        UsbPathGuard.ResolveFile(_usb, @"DEXTOR\storage\data.img")
            .Should().Be(Path.Combine(_usb, "DEXTOR", "storage", "data.img"));

        using var stream = UsbPathGuard.Open(_usb, "DEXTOR/storage/data.img", FileAccess.Read, FileShare.Read);
        new StreamReader(stream).ReadToEnd().Should().Be("stick-storage");
    }

    [Theory]
    [InlineData(@"..\host\data.img")]
    [InlineData(@"DEXTOR\..\..\host\data.img")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData(@"\\server\share\data.img")]
    [InlineData(@"DEXTOR\storage\data.img:stream")]
    [InlineData("")]
    [InlineData(null)]
    public void APathThatLeavesTheStickIsRefusedBeforeAnythingIsOpened(string? relativePath)
    {
        var action = () => UsbPathGuard.ResolveFile(_usb, relativePath);

        action.Should().Throw<VmPrelaunchException>();
    }

    [Fact]
    public void AJunctionInPlaceOfAFolderIsRefused()
    {
        // What the audit described: DEXTOR\storage replaced by a junction to a folder of the
        // computer, so that "data.img" is a host file QEMU would open for writing.
        Directory.Delete(Path.Combine(_usb, "DEXTOR", "storage"), recursive: true);
        CreateJunction(Path.Combine(_usb, "DEXTOR", "storage"), _host);
        File.Exists(Path.Combine(_usb, "DEXTOR", "storage", "data.img")).Should().BeTrue("the path string still looks like a file on the stick");

        var resolve = () => UsbPathGuard.ResolveFile(_usb, @"DEXTOR\storage\data.img");
        var open = () => UsbPathGuard.Open(_usb, @"DEXTOR\storage\data.img", FileAccess.ReadWrite, FileShare.None);

        resolve.Should().Throw<VmPrelaunchException>().WithMessage("*not an ordinary file*");
        open.Should().Throw<VmPrelaunchException>();
        File.ReadAllText(Path.Combine(_host, "data.img")).Should().Be("host-file");
    }

    [SymbolicLinkFact]
    public void ASymbolicLinkInPlaceOfTheFileIsRefused()
    {
        var image = Path.Combine(_usb, "DEXTOR", "storage", "data.img");
        File.Delete(image);
        File.CreateSymbolicLink(image, Path.Combine(_host, "data.img"));
        File.ReadAllText(image).Should().Be("host-file", "Windows follows the link for anyone who just opens the path");

        var resolve = () => UsbPathGuard.ResolveFile(_usb, @"DEXTOR\storage\data.img");
        var open = () => UsbPathGuard.Open(_usb, @"DEXTOR\storage\data.img", FileAccess.ReadWrite, FileShare.None);

        resolve.Should().Throw<VmPrelaunchException>().WithMessage("*not an ordinary file*");
        open.Should().Throw<VmPrelaunchException>();
    }

    [SymbolicLinkFact]
    public void ASymbolicLinkToAFolderHigherUpIsRefused()
    {
        Directory.Delete(Path.Combine(_usb, "DEXTOR"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(_usb, "DEXTOR"), _host);
        Directory.CreateDirectory(Path.Combine(_host, "storage"));
        File.WriteAllText(Path.Combine(_host, "storage", "data.img"), "host-file");

        var action = () => UsbPathGuard.ResolveFile(_usb, @"DEXTOR\storage\data.img");

        action.Should().Throw<VmPrelaunchException>();
    }

    [Fact]
    public void AFolderWhereAFileIsExpectedIsRefused()
    {
        var action = () => UsbPathGuard.ResolveFile(_usb, @"DEXTOR\storage");

        action.Should().Throw<VmPrelaunchException>();
    }

    [Fact]
    public void AMissingFileIsReportedAsMissing()
    {
        var action = () => UsbPathGuard.ResolveFile(_usb, @"DEXTOR\storage\absent.img");

        action.Should().Throw<VmPrelaunchException>().WithMessage("*missing*");
    }

    [Fact]
    public void AStickReachedThroughALinkedFolderIsStillTheStick()
    {
        // The root is where the operator's drive is mounted - a mounted folder, a subst
        // drive - and is not the stick's to redirect; only what lies below it is checked.
        var mounted = Path.Combine(_root, "mounted");
        CreateJunction(mounted, _usb);
        try
        {
            UsbPathGuard.ResolveFile(mounted, @"DEXTOR\storage\data.img")
                .Should().Be(Path.Combine(mounted, "DEXTOR", "storage", "data.img"));
        }
        finally
        {
            Directory.Delete(mounted);
        }
    }

    [Fact]
    public void APinnedStorageImageCannotBeSwappedYetQemuCanStillOpenItForWriting()
    {
        var image = Path.Combine(_usb, "DEXTOR", "storage", "data.img");
        using (UsbPathGuard.OpenPinned(_usb, @"DEXTOR\storage\data.img", shareWrite: true))
        {
            var delete = () => File.Delete(image);
            var replace = () => File.Move(Path.Combine(_host, "data.img"), image, overwrite: true);
            var renameFolder = () => Directory.Move(Path.Combine(_usb, "DEXTOR", "storage"), Path.Combine(_usb, "DEXTOR", "moved"));

            delete.Should().Throw<IOException>();
            replace.Should().Throw<Exception>();
            renameFolder.Should().Throw<IOException>();

            // QEMU opens its raw images with FILE_SHARE_READ only (block/file-win32.c).
            using var qemu = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            qemu.WriteByte((byte)'S');
        }

        File.ReadAllText(image).Should().StartWith("S");
        File.ReadAllText(Path.Combine(_host, "data.img")).Should().Be("host-file");
    }

    [Fact]
    public void APinnedSystemImageCanStillBeOpenedReadOnlyButNotWritten()
    {
        var image = Path.Combine(_usb, "DEXTOR", "storage", "data.img");
        using var pin = UsbPathGuard.OpenPinned(_usb, @"DEXTOR\storage\data.img", shareWrite: false);

        using (new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
        }

        var write = () => new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        write.Should().Throw<IOException>();
    }

    internal static void CreateJunction(string link, string target)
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

/// <summary>
/// A test that needs a symbolic link. Windows lets only administrators and Developer Mode
/// create one; elsewhere the test is reported as skipped rather than as passed. The junction
/// tests, which need no privilege, cover a link in place of a folder everywhere.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SymbolicLinkFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Allowed = new(() =>
    {
        var probe = Path.Combine(Path.GetTempPath(), "dextor-symlink-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.CreateSymbolicLink(probe, Path.Combine(Path.GetTempPath(), "dextor-symlink-probe-target"));
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    });

    public SymbolicLinkFactAttribute()
    {
        if (!Allowed.Value) Skip = "Creating a symbolic link needs administrator rights or Developer Mode on this computer.";
    }
}