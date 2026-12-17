using DexTor.Contracts;

using FluentAssertions;

using Xunit;

namespace DexTor.Contracts.Tests;

/// <summary>
/// Windows tools are started by their full path under the system directory, never by a
/// bare name that Windows would look for beside the launcher first.
/// </summary>
public sealed class SystemToolsTests
{
    public static TheoryData<string> Tools => new()
    {
        SystemTools.DiskPart,
        SystemTools.Dism,
        SystemTools.BcdEdit,
        SystemTools.Shutdown,
        SystemTools.PowerShell
    };

    [Theory]
    [MemberData(nameof(Tools))]
    public void EveryToolIsAnExistingFileUnderTheSystemDirectory(string path)
    {
        Path.IsPathFullyQualified(path).Should().BeTrue();
        path.Should().StartWith(Environment.SystemDirectory + Path.DirectorySeparatorChar);
        File.Exists(path).Should().BeTrue();
    }

    [Theory]
    [InlineData(@"C:\tools\dism.exe")]
    [InlineData(@"..\dism.exe")]
    [InlineData(@"drivers\..\..\dism.exe")]
    [InlineData(" ")]
    public void OnlyANameInsideTheSystemDirectoryIsAccepted(string name)
    {
        var resolve = () => SystemTools.InSystemDirectory(name);

        resolve.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A32BitProcessOn64BitWindowsReachesTheRealSystemDirectory()
    {
        // System32 is redirected to SysWOW64 for such a process, and SysWOW64 has no diskpart.
        SystemTools.ResolveSystemDirectory(@"C:\Windows\system32", @"C:\Windows", is64BitOperatingSystem: true, is64BitProcess: false)
            .Should().Be(@"C:\Windows\Sysnative");
        SystemTools.ResolveSystemDirectory(@"C:\Windows\system32", @"C:\Windows", is64BitOperatingSystem: true, is64BitProcess: true)
            .Should().Be(@"C:\Windows\system32");
        SystemTools.ResolveSystemDirectory(@"C:\Windows\system32", @"C:\Windows", is64BitOperatingSystem: false, is64BitProcess: false)
            .Should().Be(@"C:\Windows\system32");
    }

    [Fact]
    public void AnUnknownSystemDirectoryIsAnErrorNotABareName()
    {
        var resolve = () => SystemTools.ResolveSystemDirectory(string.Empty, string.Empty, true, true);

        resolve.Should().Throw<PlatformNotSupportedException>();
    }

    [Fact]
    public void PowerShellRunsOneEncodedCommandWithOnlyWindowsOwnModules()
    {
        var startInfo = SystemTools.PowerShellCommand("Get-Disk -Number 3");

        startInfo.FileName.Should().Be(SystemTools.PowerShell);
        startInfo.UseShellExecute.Should().BeFalse();
        startInfo.Arguments.Should().StartWith("-NoLogo -NoProfile -NonInteractive -EncodedCommand ");
        var encoded = startInfo.Arguments.Split(' ')[^1];
        System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(encoded)).Should().Be("Get-Disk -Number 3");
        // Not the user's Documents\WindowsPowerShell\Modules, which needs no rights to write to.
        startInfo.Environment["PSModulePath"].Should().Be(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules"));
    }
}
