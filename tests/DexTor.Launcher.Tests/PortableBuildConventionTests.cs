using DexTor.Contracts;

using FluentAssertions;

using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The portable launcher runs from its one file and unpacks none of its code.
/// </summary>
/// <remarks>
/// With <c>IncludeAllContentForSelfExtract</c> .NET unpacked every assembly into
/// <c>%TEMP%\.net</c> at each start and loaded it from there unchecked. The copy of the
/// launcher that writes the USB drive runs as administrator, so it ran whatever lay in a
/// folder any program of the user can write to. These tests keep the switch out of the build
/// and keep working what used to depend on the unpacked files.
/// </remarks>
public sealed partial class PortableBuildConventionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("dextor-portable-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // "/p" as an argument of its own, however it is quoted or listed.
    [System.Text.RegularExpressions.GeneratedRegex("""(^|[\s'"(,])/p(\s|['",)]|$)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex PasswordSwitch();

    private static string RepositoryFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DexTor.sln")))
            {
                return Path.Combine([directory.FullName, .. parts]);
            }
        }

        throw new InvalidOperationException("DexTor.sln was not found above the test output directory.");
    }

    [Theory]
    [InlineData("IncludeAllContentForSelfExtract")]
    [InlineData("IncludeNativeLibrariesForSelfExtract")]
    public void NoBuildUnpacksTheLaunchersCodeIntoATemporaryFolder(string property)
    {
        var sources = new[]
        {
            RepositoryFile("build-portable.bat"),
            RepositoryFile("Directory.Build.props"),
            RepositoryFile("src", "DexTor.Launcher", "DexTor.Launcher.csproj"),
            RepositoryFile("src", "DexTor.Provisioner", "DexTor.Provisioner.csproj"),
            RepositoryFile("scripts", "build-release.ps1"),
            RepositoryFile("scripts", "build-store-package.ps1")
        };

        foreach (var source in sources)
        {
            var switchedOn = File.ReadLines(source)
                .Where(line => !line.TrimStart().StartsWith("rem ", StringComparison.OrdinalIgnoreCase)
                    && !line.TrimStart().StartsWith('#')
                    && !line.TrimStart().StartsWith("<!--", StringComparison.Ordinal))
                .Where(line => line.Contains(property, StringComparison.OrdinalIgnoreCase)
                    && line.Contains("true", StringComparison.OrdinalIgnoreCase));

            switchedOn.Should().BeEmpty($"{Path.GetFileName(source)} must not make .NET extract the program to %TEMP%\\.net");
        }
    }

    [Fact]
    public void ThePortableBuildIsASingleFileAndStopsIfALibraryIsLeftOutside()
    {
        var script = File.ReadAllText(RepositoryFile("build-portable.bat"));

        script.Should().Contain("-p:PublishSingleFile=true");
        script.Should().Contain(":LOOSE_LIBRARIES", "a build that cannot fit into the one file must fail, not ship incomplete");
    }

    [Theory]
    [InlineData("DexTor.Launcher")]
    [InlineData("DexTor.Provisioner")]
    public void TheProgramsThatRunElevatedIgnoreStartupHooks(string project)
    {
        // DOTNET_STARTUP_HOOKS names an assembly .NET runs before Main. The variable can be
        // set for a user without administrator rights; the elevated copy must not obey it.
        File.ReadAllText(RepositoryFile("src", project, project + ".csproj"))
            .Should().Contain("<StartupHookSupport>false</StartupHookSupport>");
        var runtimeConfig = Path.Combine(AppContext.BaseDirectory, project + ".runtimeconfig.json");
        if (File.Exists(runtimeConfig))
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(runtimeConfig));
            document.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties")
                .GetProperty("System.StartupHookProvider.IsSupported").GetBoolean().Should().BeFalse();
        }
    }

    [Fact]
    public void NoBuildScriptPutsTheCertificatePasswordOnACommandLine()
    {
        // signtool takes a .pfx password only as "/p <password>": readable by every program of
        // the user while it runs, and kept by build logs. The certificate is given by
        // thumbprint instead; a .pfx is imported for the moment by import-signing-pfx.ps1,
        // which reads the password from the environment itself.
        var portable = File.ReadAllText(RepositoryFile("build-portable.bat"));
        portable.Should().NotContain("%DEXTOR_SIGN_PASSWORD%").And.NotContain("!DEXTOR_SIGN_PASSWORD!");
        portable.Should().Contain("import-signing-pfx.ps1");

        var scripts = Directory.GetFiles(Path.GetDirectoryName(RepositoryFile("scripts", "check.ps1"))!, "*.ps1")
            .Append(RepositoryFile("build-portable.bat"));
        foreach (var script in scripts)
        {
            var offences = File.ReadLines(script)
                .Where(line => !line.TrimStart().StartsWith("rem ", StringComparison.OrdinalIgnoreCase) && !line.TrimStart().StartsWith('#'))
                .Where(line => line.Contains("signtool", StringComparison.OrdinalIgnoreCase)
                    && PasswordSwitch().IsMatch(line));

            offences.Should().BeEmpty($"{Path.GetFileName(script)} must not pass a password to signtool");
        }

        File.ReadAllText(RepositoryFile("scripts", "import-signing-pfx.ps1"))
            .Should().Contain("$env:DEXTOR_SIGN_PASSWORD").And.NotContain("[string]$Password");
    }

    [Fact]
    public void EveryBuildThatShipsOrPinsQemuStopsWhenThePinsDisagree()
    {
        // The launcher refuses a runtime whose files are not exactly the pinned ones, so a
        // build whose payload or manifest disagrees with the pins must not come out at all.
        foreach (var script in new[] { "build-release.ps1", "build-store-package.ps1" })
        {
            var text = File.ReadAllText(RepositoryFile("scripts", script));
            text.Should().Contain("Assert-QemuPayloadMatchesPins", $"{script} packages a QEMU payload");
            text.Should().Contain("Assert-QemuPinsMatchManifest");
        }

        File.ReadAllText(RepositoryFile("build-portable.bat")).Should().Contain("update-qemu-runtime-pins.ps1\" -CheckManifestOnly");
        File.ReadAllText(RepositoryFile("scripts", "lib", "QemuRuntimePins.ps1")).Should().Contain("update-qemu-runtime-pins.ps1", "the failure says how to regenerate the pins");
        // Signing the bundled QEMU would change the pinned files.
        File.ReadAllText(RepositoryFile("scripts", "build-release.ps1")).Should().Contain("$qemuPayloadPrefix");
    }

    [Fact]
    public void AFolderBuildKeepsTheManifestBesideTheExecutable()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "app", "runtime"));
        File.WriteAllText(Path.Combine(_directory, "app", "runtime", PortableRuntimeManifest.ManifestFileName), "{}");

        PortableRuntimeManifest.Prepare(Path.Combine(_directory, "app"), Path.Combine(_directory, "cache"))
            .Should().BeNull("the session host then reads the file next to the program, as before");
        Directory.Exists(Path.Combine(_directory, "cache")).Should().BeFalse("nothing is written for a folder build");
    }

    [Fact]
    public void ARuntimeThatBringsItsOwnFileListKeepsIt()
    {
        var bundled = Path.Combine(_directory, "app", "runtime", "qemu");
        Directory.CreateDirectory(bundled);
        File.WriteAllText(Path.Combine(bundled, "qemu-runtime-files.json"), "{}");
        var cached = Path.Combine(_directory, "cache", $"qemu-{QemuRuntimeDistribution.Default.Version}");
        Directory.CreateDirectory(cached);
        File.WriteAllText(Path.Combine(cached, "qemu-runtime-files.json"), "{}");

        PortableRuntimeManifest.Resolve(Path.Combine(_directory, "app"), Path.Combine(_directory, "empty")).Should().BeNull();
        PortableRuntimeManifest.Resolve(Path.Combine(_directory, "elsewhere"), Path.Combine(_directory, "cache")).Should().BeNull();
    }

    [Fact]
    public void TheSingleFileLauncherWritesTheManifestItCarriesIntoTheRuntimeCache()
    {
        var application = Path.Combine(_directory, "Downloads");
        var cache = Path.Combine(_directory, "cache", "Runtime");
        Directory.CreateDirectory(application);

        var path = PortableRuntimeManifest.Prepare(application, cache);

        path.Should().Be(Path.Combine(cache, PortableRuntimeManifest.ManifestFileName));
        File.ReadAllBytes(path!).Should().Equal(PortableRuntimeManifest.ReadEmbedded());
        Directory.GetFileSystemEntries(application).Should().BeEmpty("nothing appears beside the portable file");
        Directory.GetFiles(cache).Should().ContainSingle("no staging file is left behind");
        // It is the manifest the session host's runtime check understands.
        var runtime = Path.Combine(cache, $"qemu-{QemuRuntimeDistribution.Default.Version}");
        Directory.CreateDirectory(Path.Combine(runtime, "share"));
        File.WriteAllText(Path.Combine(runtime, "qemu-system-x86_64.exe"), string.Empty);
        DexTor.Qemu.VmPrelaunchGate.ValidateRuntime(runtime, path!)
            .Should().Be(Path.Combine(runtime, "qemu-system-x86_64.exe"));
    }

    [Fact]
    public void AManifestThatWasChangedOrRemovedIsPutBack()
    {
        var cache = Path.Combine(_directory, "cache", "Runtime");
        var path = PortableRuntimeManifest.Prepare(Path.Combine(_directory, "Downloads"), cache)!;

        File.WriteAllText(path, "{\"runtime\":{\"files\":[]}}");
        PortableRuntimeManifest.Prepare(Path.Combine(_directory, "Downloads"), cache);
        File.ReadAllBytes(path).Should().Equal(PortableRuntimeManifest.ReadEmbedded());

        File.Delete(path);
        PortableRuntimeManifest.Prepare(Path.Combine(_directory, "Downloads"), cache);
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public void TheCacheCleanerLeavesTheManifestAlone()
    {
        var root = Path.Combine(_directory, "DexTor");
        var path = PortableRuntimeManifest.Prepare(Path.Combine(_directory, "Downloads"), Path.Combine(root, "Runtime"))!;

        TemporaryCacheCleaner.Clean(root, DateTime.UtcNow);

        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public void TheFontLicenceTravelsInsideTheLauncher()
    {
        using var licence = typeof(LauncherWizardWindow).Assembly
            .GetManifestResourceStream("DexTor.Launcher.Assets.Fonts.Inter-LICENSE.txt");

        licence.Should().NotBeNull("the single file carries the Inter licence with the Inter fonts");
        licence!.Length.Should().BeGreaterThan(1000);
    }
}
