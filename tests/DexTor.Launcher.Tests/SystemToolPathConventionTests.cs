using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

using FluentAssertions;

using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// No program is started by a bare name, anywhere in the product.
/// </summary>
/// <remarks>
/// Windows looks for a bare name in the folder of the running program first. The portable
/// launcher sits wherever it was downloaded to, and part of it runs as administrator, so
/// a file planted beside it under a system tool's name would be started with those
/// rights. These tests read the sources: a new <c>Process.Start("something.exe")</c> fails
/// here, whoever adds it and wherever.
/// </remarks>
public sealed partial class SystemToolPathConventionTests
{
    /// <summary>The one file that may spell a Windows tool's name: it turns it into a full path.</summary>
    private const string SystemToolsFile = "SystemTools.cs";

    [Fact]
    public void NoProcessIsStartedFromAStringLiteral()
    {
        // A literal can only be a bare name or a hard-coded path; both are wrong. The file
        // name always comes from SystemTools, the running executable, or a verified path.
        var offences = SourceLines()
            .Where(line => line.File != SystemToolsFile && StartFromLiteral().IsMatch(line.Text))
            .Select(line => line.ToString())
            .ToList();

        offences.Should().BeEmpty("a process must be started by a full path, never by a name written in place");
    }

    [Fact]
    public void NoWindowsToolIsNamedOutsideSystemTools()
    {
        var offences = SourceLines()
            .Where(line => line.File != SystemToolsFile && BareToolLiteral().IsMatch(line.Text))
            .Select(line => line.ToString())
            .ToList();

        offences.Should().BeEmpty("Windows tools are reached through DexTor.Contracts.SystemTools, by full path");
    }

    [Fact]
    public void NoCommandLineIsHandedToAShell()
    {
        // "cmd /c ..." and "powershell -Command ..." parse text; nothing here may need that.
        var offences = SourceLines()
            .Where(line => ShellCommandLine().IsMatch(line.Text))
            .Select(line => line.ToString())
            .ToList();

        offences.Should().BeEmpty();
    }

    [Theory]
    [InlineData("var info = new ProcessStartInfo(\"dism.exe\")", true)]
    [InlineData("var info = new ProcessStartInfo(@\"C:\\Windows\\System32\\dism.exe\")", true)]
    [InlineData("using var process = Process.Start(\"shutdown\", \"/r /t 0\");", true)]
    [InlineData("FileName = \"powershell.exe\",", true)]
    [InlineData("FileName = $\"{tool}.exe\",", true)]
    [InlineData("var info = new ProcessStartInfo(SystemTools.Dism)", false)]
    [InlineData("FileName = installerPath,", false)]
    [InlineData("using var process = Process.Start(startInfo);", false)]
    public void TheScanRecognisesAStartFromALiteral(string line, bool offence) =>
        StartFromLiteral().IsMatch(line).Should().Be(offence);

    [Theory]
    [InlineData("Run(\"bcdedit.exe\", arguments);", true)]
    [InlineData("var tool = \"PowerShell.EXE\";", true)]
    [InlineData("public const string ShutdownEvent = \"SHUTDOWN\";", false)]
    [InlineData("var tool = \"cmd\";", true)]
    [InlineData("return (false, \"diskpart.exe could not be started.\");", false)]
    [InlineData("Path.Combine(runtimePath, \"qemu-system-x86_64.exe\")", false)]
    public void TheScanRecognisesABareToolName(string line, bool offence) =>
        BareToolLiteral().IsMatch(line).Should().Be(offence);

    [Fact]
    public void EveryDexTorAssemblyLooksForNativeLibrariesInSystem32Only()
    {
        // Set once in Directory.Build.props. Without it a P/Invoke by bare name is searched
        // for beside the assembly and the program before the system directory.
        var assemblies = new[]
        {
            typeof(DexTor.Launcher.LauncherWizardWindow).Assembly,
            typeof(DexTor.Provisioner.ProvisionerCommand).Assembly,
            typeof(DexTor.SessionHost.SessionHostService).Assembly,
            typeof(DexTor.Contracts.SystemTools).Assembly,
            typeof(DexTor.Platform.Windows.WindowsHostProbe).Assembly,
            typeof(DexTor.Qemu.VmPrelaunchGate).Assembly,
            typeof(DexTor.Release.ImageSigningKey).Assembly,
            typeof(DexTor.Application.Localizer).Assembly
        };

        foreach (var assembly in assemblies)
        {
            assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()
                .Should().NotBeNull($"{assembly.GetName().Name} must pin its native library search path")
                .And.Subject.As<DefaultDllImportSearchPathsAttribute>().Paths.Should().Be(DllImportSearchPath.System32);
        }
    }

    private sealed record SourceLine(string File, string RelativePath, int Number, string Text)
    {
        public override string ToString() => $"{RelativePath}:{Number}: {Text.Trim()}";
    }

    private static IEnumerable<SourceLine> SourceLines()
    {
        var source = Path.Combine(RepositoryRoot(), "src");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();
        files.Should().NotBeEmpty("the scan must have something to read");
        foreach (var file in files)
        {
            var number = 0;
            foreach (var text in File.ReadLines(file))
            {
                number++;
                // Comments explain what the code avoids and may name the tools.
                var trimmed = text.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*')) continue;
                yield return new SourceLine(Path.GetFileName(file), Path.GetRelativePath(source, file), number, text);
            }
        }
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DexTor.sln"))) return directory.FullName;
        }

        throw new InvalidOperationException("DexTor.sln was not found above the test output directory.");
    }

    [GeneratedRegex("""(ProcessStartInfo\s*\(|Process\.Start\s*\(|\bFileName\s*=)\s*[$@]{0,2}"|\bnew\s*\(\s*[$@]{0,2}"[^"]*\.(exe|com|cmd|bat)"\s*\)""", RegexOptions.IgnoreCase)]
    private static partial Regex StartFromLiteral();

    private const string ToolNames =
        "powershell|pwsh|cmd|dism|bcdedit|shutdown|diskpart|reg|sc|netsh|wmic|mountvol|explorer|rundll32|regsvr32|schtasks|"
        + "taskkill|icacls|takeown|msiexec|wscript|cscript|mshta|certutil|bitsadmin|fsutil|chkdsk|bootsect|manage-bde";

    // With ".exe" in any spelling; without it only in lower case, so that a protocol word
    // such as QMP's "SHUTDOWN" is not taken for the tool.
    [GeneratedRegex("[$@]{0,2}\"((?i:(" + ToolNames + ")\\.exe)|(" + ToolNames + "))\"")]
    private static partial Regex BareToolLiteral();

    [GeneratedRegex("""(cmd(\.exe)?\s+/[ck]\b|powershell(\.exe)?\s+-(c|command)\b|-Command\s)""", RegexOptions.IgnoreCase)]
    private static partial Regex ShellCommandLine();
}
