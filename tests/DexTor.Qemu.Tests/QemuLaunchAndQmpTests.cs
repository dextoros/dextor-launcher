using System.Text.Json;
using DexTor.Contracts;
using FluentAssertions;
using Xunit;

namespace DexTor.Qemu.Tests;

public sealed class QemuLaunchAndQmpTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-qemu-plan-" + Guid.NewGuid().ToString("N"));

    public QemuLaunchAndQmpTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void BuildUsesWhpxReadOnlyCdPersistentVirtioAndQmpStdio()
    {
        var executable = Write("qemu-system-x86_64.exe");
        var iso = Write("DexTor OS.iso");
        var data = Write("data.img");
        var request = new SessionStartRequest(Guid.NewGuid(), iso, iso, data, new string('a', 64), 4096, 4);

        var plan = QemuLaunchPlanBuilder.Build(executable, new ResolvedSystemImage(iso, SystemImageLocation.TemporaryCache), request);

        plan.Arguments.Should().ContainInOrder("-accel", "whpx");
        plan.Arguments.Should().NotContain("-cpu");
        plan.Arguments.Should().ContainInOrder("-smp", "cores=4", "-m", "4096M");
        // order=, not once=: any reset boots the system image again.
        plan.Arguments.Should().ContainInOrder("-boot", "order=d,menu=off,splash-time=0");
        plan.Arguments.Should().Contain("-no-reboot",
            "a reset in place under WHPX left the guest paused or blank; a restart from inside ends QEMU and the launcher starts it again");
        plan.Arguments.Should().ContainInOrder("-netdev", "user,id=dextor-net", "-device", "virtio-net-pci,netdev=dextor-net,romfile=");
        plan.Arguments.Should().NotContain("-fw_cfg", "a request without guest settings leaves the guest as it boots from the stick");
        plan.Arguments.Should().Contain(argument => argument.Contains("if=ide,index=2,media=cdrom,readonly=on,format=raw", StringComparison.Ordinal));
        plan.Arguments.Should().ContainInOrder("-object", "iothread,id=dataio");
        plan.Arguments.Should().Contain(argument => argument.Contains("if=none,id=dextor-data,format=raw,cache=writeback,aio=threads", StringComparison.Ordinal));
        plan.Arguments.Should().ContainInOrder("-device", "virtio-blk-pci,drive=dextor-data,serial=DEXTOR_DATA,iothread=dataio");
        QemuLaunchPlanBuilder.GuestPrivateStorageByIdPath.Should().Be("/dev/disk/by-id/virtio-DEXTOR_DATA");
        plan.Arguments.Should().ContainInOrder("-device", "ich9-usb-ehci1", "-device", "usb-tablet");
        plan.Arguments.Should().ContainInOrder("-vga", "virtio");
        plan.Arguments.Should().ContainInOrder("-display", "sdl,gl=off,grab-mod=rctrl");
        plan.Arguments.Should().ContainInOrder("-name", "DexTor OS");
        // GRUB in DexTor OS hides its menu when it finds this OEM string.
        plan.Arguments.Should().ContainInOrder("-smbios", "type=11,value=DEXTOR_LAUNCHER");
        plan.Arguments.Should().ContainInOrder(
            "-audiodev", "sdl,id=dextor-audio",
            "-device", "intel-hda",
            "-device", "hda-output,audiodev=dextor-audio");
        plan.Arguments.Should().NotContain(argument => argument.Contains("hda-duplex", StringComparison.Ordinal)
            || argument.Contains("hda-micro", StringComparison.Ordinal), "the host microphone is never offered to the guest");
        plan.Arguments.Should().NotContain("-full-screen");
        plan.Arguments.Should().ContainInOrder("-qmp", "stdio");
        plan.Arguments.Should().NotContain("-snapshot");
    }

    [Fact]
    public void NothingOfTheComputerIsOpenedToTheGuestOrToTheNetwork()
    {
        var executable = Write("qemu-system-x86_64.exe");
        var iso = Write("DexTor OS.iso");
        var data = Write("data.img");
        var request = new SessionStartRequest(Guid.NewGuid(), iso, iso, data, new string('a', 64), 4096, 4,
            GuestLocale: "de_DE.UTF-8", BuildChannel: "test", DisplayWidth: 1920, DisplayHeight: 1080, GuestTimeZone: "Europe/Berlin");

        var arguments = QemuLaunchPlanBuilder.Build(executable, new ResolvedSystemImage(iso, SystemImageLocation.TemporaryCache), request).Arguments;

        // User-mode networking with nothing added to it: no port of the computer forwarded
        // to the guest or from it, no folder shared over SMB or TFTP. QEMU 11.1 has no
        // option that keeps the guest's way out and closes its way to the computer's own
        // services (10.0.2.2); restrict=on would close both, and Tor needs the way out.
        arguments.Should().ContainInOrder("-netdev", "user,id=dextor-net");
        arguments.Where(argument => argument.StartsWith("user,", StringComparison.Ordinal)).Should().Equal("user,id=dextor-net");
        arguments.Should().NotContain(argument => argument.Contains("hostfwd", StringComparison.Ordinal)
            || argument.Contains("guestfwd", StringComparison.Ordinal)
            || argument.Contains("smb=", StringComparison.Ordinal)
            || argument.Contains("tftp=", StringComparison.Ordinal));
        // The control channels stay off the network: QMP on the process's own pipes, the
        // guest's signals on a named pipe; no TCP or telnet listener, no VNC, no SPICE.
        arguments.Should().ContainInOrder("-qmp", "stdio");
        arguments.Should().NotContain(argument => argument.Contains("tcp:", StringComparison.Ordinal)
            || argument.Contains("telnet:", StringComparison.Ordinal)
            || argument.Contains("server=on", StringComparison.Ordinal));
        arguments.Should().NotContain(["-vnc", "-spice", "-monitor", "-serial", "-gdb", "-s"]);
        // No folder, no USB device and no microphone of the computer goes to the guest.
        arguments.Should().NotContain(argument => argument.Contains("virtfs", StringComparison.Ordinal)
            || argument.Contains("usb-host", StringComparison.Ordinal)
            || argument.Contains("fat:", StringComparison.Ordinal)
            || argument.Contains("hda-duplex", StringComparison.Ordinal)
            || argument.Contains("hda-micro", StringComparison.Ordinal));
    }

    [Fact]
    public void TheWizardsLanguageAndTheBuildChannelReachTheGuestThroughFwCfg()
    {
        var executable = Write("qemu-system-x86_64.exe");
        var iso = Write("DexTor OS.iso");
        var data = Write("data.img");
        var request = new SessionStartRequest(Guid.NewGuid(), iso, iso, data, new string('a', 64), 4096, 4,
            GuestLocale: "de_DE.UTF-8", BuildChannel: "test");

        var plan = QemuLaunchPlanBuilder.Build(executable, new ResolvedSystemImage(iso, SystemImageLocation.TemporaryCache), request);

        plan.Arguments.Should().ContainInOrder("-fw_cfg", "name=opt/org.dextoros/locale,string=de_DE.UTF-8");
        plan.Arguments.Should().ContainInOrder("-fw_cfg", "name=opt/org.dextoros/channel,string=test");
    }

    [Fact]
    public void AGuestSettingThatIsNotAPlainTokenIsLeftOutRatherThanSplitByQemu()
    {
        var executable = Write("qemu-system-x86_64.exe");
        var iso = Write("DexTor OS.iso");
        var data = Write("data.img");
        var request = new SessionStartRequest(Guid.NewGuid(), iso, iso, data, new string('a', 64), 4096, 4,
            GuestLocale: "de_DE.UTF-8,file=C:/x", BuildChannel: "test");

        var plan = QemuLaunchPlanBuilder.Build(executable, new ResolvedSystemImage(iso, SystemImageLocation.TemporaryCache), request);

        plan.Arguments.Should().NotContain(argument => argument.Contains("locale", StringComparison.Ordinal));
        plan.Arguments.Should().ContainInOrder("-fw_cfg", "name=opt/org.dextoros/channel,string=test");
    }

    [Theory]
    [InlineData("Europe/Berlin")]
    [InlineData("America/Argentina/Buenos_Aires")]
    [InlineData("Etc/GMT+5")]
    [InlineData("Etc/GMT-14")]
    [InlineData("UTC")]
    // Legacy names go through as they are: nothing is normalised.
    [InlineData("Asia/Saigon")]
    [InlineData("Asia/Calcutta")]
    public void TheWindowsTimeZoneReachesTheGuestThroughFwCfgAndTheClockStaysInUtc(string timeZone)
    {
        var plan = BuildWithTimeZone(timeZone);

        plan.Arguments.Should().ContainInOrder("-fw_cfg", $"name=opt/org.dextoros/timezone,string={timeZone}");
        plan.Arguments.Should().NotContain("-rtc", "the VM clock stays in UTC; the guest applies the zone itself");
        plan.Arguments.Should().NotContain(argument => argument.Contains("base=localtime", StringComparison.Ordinal));
    }

    [Fact]
    public void ATimeZoneOfExactly64BytesIsPassed()
    {
        var timeZone = "Etc/" + new string('a', 60);

        var plan = BuildWithTimeZone(timeZone);

        plan.Arguments.Should().ContainInOrder("-fw_cfg", $"name=opt/org.dextoros/timezone,string={timeZone}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Asia/東京")]
    [InlineData("Europe/Zürich")]
    [InlineData("Europe/Berlin\n")]
    [InlineData("Europe/Berlin\r\nEurope/Paris")]
    [InlineData("Europe\r/Berlin")]
    [InlineData("Europe/Berlin,file=C:/x")]
    [InlineData("Europe/Ber lin")]
    [InlineData(" Europe/Berlin")]
    [InlineData("Europe/Berlin ")]
    [InlineData("Europe/\tBerlin")]
    [InlineData(" ")]
    [InlineData("Europe/Berlin\0")]
    public void ATimeZoneThatIsNotAPlainAsciiNameIsLeftOutEntirely(string? timeZone)
    {
        var plan = BuildWithTimeZone(timeZone);

        plan.Arguments.Should().NotContain(argument => argument.Contains("timezone", StringComparison.Ordinal));
        // The other guest settings are not affected by a zone that is left out.
        plan.Arguments.Should().ContainInOrder("-fw_cfg", "name=opt/org.dextoros/locale,string=de_DE.UTF-8");
        plan.Arguments.Should().ContainInOrder("-fw_cfg", "name=opt/org.dextoros/channel,string=test");
    }

    [Fact]
    public void ATimeZoneLongerThan64BytesIsLeftOutNotTruncated()
    {
        var plan = BuildWithTimeZone("Etc/" + new string('a', 61));

        plan.Arguments.Should().NotContain(argument => argument.Contains("timezone", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("on")]
    [InlineData("off")]
    public void WindowsNumLockReachesTheGuestThroughFwCfg(string numLock)
    {
        var plan = BuildWithTimeZone("Europe/Berlin", numLock);

        plan.Arguments.Should().ContainInOrder("-fw_cfg", $"name=opt/org.dextoros/numlock,string={numLock}");
        plan.Arguments.Count(argument => argument.Contains("numlock", StringComparison.Ordinal)).Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("On")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("on\n")]
    [InlineData("on,file=C:/x")]
    public void ANumLockOtherThanOnOrOffIsLeftOutAndTheGuestKeepsItsDefault(string? numLock)
    {
        var plan = BuildWithTimeZone("Europe/Berlin", numLock);

        plan.Arguments.Should().NotContain(argument => argument.Contains("numlock", StringComparison.Ordinal));
        plan.Arguments.Should().ContainInOrder("-fw_cfg", "name=opt/org.dextoros/timezone,string=Europe/Berlin");
    }

    private QemuLaunchPlan BuildWithTimeZone(string? timeZone, string? numLock = null)
    {
        var executable = Write("qemu-system-x86_64.exe");
        var iso = Write("DexTor OS.iso");
        var data = Write("data.img");
        var request = new SessionStartRequest(Guid.NewGuid(), iso, iso, data, new string('a', 64), 4096, 4,
            GuestLocale: "de_DE.UTF-8", BuildChannel: "test", GuestTimeZone: timeZone, GuestNumLock: numLock);
        return QemuLaunchPlanBuilder.Build(executable, new ResolvedSystemImage(iso, SystemImageLocation.TemporaryCache), request);
    }

    [Fact]
    public async Task HandshakeAcceptsGreetingAndNegotiatesCapabilitiesAndVersion()
    {
        var input = string.Join(Environment.NewLine,
            "{\"QMP\":{\"version\":{},\"capabilities\":[]}}",
            "{\"return\":{}}",
            "{\"return\":{\"qemu\":{\"major\":11,\"minor\":1,\"micro\":0}}}",
            "{\"return\":{\"status\":\"running\",\"running\":true}}");
        using var reader = new StringReader(input);
        using var writer = new StringWriter();
        await using var channel = new QmpStreamChannel(reader, writer);

        await channel.HandshakeAsync();

        var commands = writer.ToString();
        commands.Should().Contain("qmp_capabilities");
        commands.Should().Contain("query-version");
        commands.Should().Contain("query-status");
    }

    [Fact]
    public async Task HandshakeContinuesPausedGuestAndRequiresRunningState()
    {
        var input = string.Join(Environment.NewLine,
            "{\"QMP\":{}}",
            "{\"return\":{}}",
            "{\"return\":{}}",
            "{\"return\":{\"status\":\"paused\"}}",
            "{\"return\":{}}",
            "{\"return\":{\"status\":\"running\"}}");
        using var writer = new StringWriter();
        await using var channel = new QmpStreamChannel(new StringReader(input), writer);

        await channel.HandshakeAsync();

        writer.ToString().Should().Contain("\"execute\":\"cont\"");
    }

    [Fact]
    public async Task HandshakeRejectsQmpError()
    {
        var input = string.Join(Environment.NewLine,
            "{\"QMP\":{}}",
            "{\"error\":{\"class\":\"CommandNotFound\"}}");
        await using var channel = new QmpStreamChannel(new StringReader(input), new StringWriter());

        var action = () => channel.HandshakeAsync();

        await action.Should().ThrowAsync<IOException>();
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string Write(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [1]);
        return path;
    }
}
