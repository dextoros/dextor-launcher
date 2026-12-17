namespace DexTor.Contracts;

/// <summary>Full paths of the Windows tools DexTor starts.</summary>
/// <remarks>
/// A tool started by its bare name is looked for in the folder of the running program
/// first. The portable launcher usually sits in Downloads, so a file called
/// <c>dism.exe</c> or <c>powershell.exe</c> planted beside it would be started instead of
/// the Windows one - by the elevated USB provisioner, as administrator. Every Windows tool
/// is therefore started by its full path under the real system directory, and this class
/// is the only place that names them (SystemToolPathConventionTests keeps it that way).
/// </remarks>
public static class SystemTools
{
    /// <summary>The 64-bit system directory as this process has to spell it.</summary>
    public static string SystemDirectory { get; } = ResolveSystemDirectory(
        Environment.SystemDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.Is64BitOperatingSystem,
        Environment.Is64BitProcess);

    public static string DiskPart => InSystemDirectory("diskpart.exe");

    public static string Dism => InSystemDirectory("dism.exe");

    public static string BcdEdit => InSystemDirectory("bcdedit.exe");

    public static string Shutdown => InSystemDirectory("shutdown.exe");

    /// <summary>Windows PowerShell 5.1, which every supported Windows carries.</summary>
    public static string PowerShell => InSystemDirectory(@"WindowsPowerShell\v1.0\powershell.exe");

    /// <summary>
    /// Start information for one fixed Windows PowerShell command, with its output captured.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The command travels as <c>-EncodedCommand</c>, so nothing in it is parsed by a shell.
    /// It must be a constant apart from numbers: no text that came from outside the program
    /// is ever put into it.
    /// </para>
    /// <para>
    /// PowerShell finds <c>Get-Disk</c> and the like by walking <c>PSModulePath</c>, and by
    /// default the first folder on it is the user's own <c>Documents\WindowsPowerShell\Modules</c>.
    /// A module left there under the right name would be loaded into the elevated
    /// provisioner's PowerShell. The child therefore gets a module path that holds only the
    /// modules Windows itself ships; Windows PowerShell keeps a path it was handed.
    /// </para>
    /// </remarks>
    public static System.Diagnostics.ProcessStartInfo PowerShellCommand(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command));
        var startInfo = new System.Diagnostics.ProcessStartInfo(PowerShell)
        {
            Arguments = $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment["PSModulePath"] = InSystemDirectory(@"WindowsPowerShell\v1.0\Modules");
        return startInfo;
    }

    /// <summary>The full path of <paramref name="relativePath"/> under the system directory.</summary>
    public static string InSystemDirectory(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathRooted(relativePath) || relativePath.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("A path relative to the system directory is required.", nameof(relativePath));
        }

        return Path.Combine(SystemDirectory, relativePath);
    }

    /// <summary>
    /// Where the 64-bit tools are for a process of the given bitness.
    /// </summary>
    /// <remarks>
    /// For a 32-bit process on 64-bit Windows, <c>System32</c> is silently redirected to
    /// <c>SysWOW64</c>, which has no <c>diskpart.exe</c> or <c>bcdedit.exe</c>;
    /// <c>Sysnative</c> is the name such a process reaches the real directory by. DexTor is
    /// built for x64 only, so this is a guard, not a supported configuration.
    /// </remarks>
    internal static string ResolveSystemDirectory(
        string systemDirectory,
        string windowsDirectory,
        bool is64BitOperatingSystem,
        bool is64BitProcess)
    {
        var resolved = is64BitOperatingSystem && !is64BitProcess && !string.IsNullOrEmpty(windowsDirectory)
            ? Path.Combine(windowsDirectory, "Sysnative")
            : systemDirectory;
        if (string.IsNullOrEmpty(resolved) || !Path.IsPathFullyQualified(resolved))
        {
            throw new PlatformNotSupportedException("The Windows system directory could not be determined.");
        }

        return resolved;
    }
}
