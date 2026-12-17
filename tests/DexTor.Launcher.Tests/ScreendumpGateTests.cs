using FluentAssertions;
using Xunit;

using DexTor.SessionHost;

namespace DexTor.Launcher.Tests;

/// <summary>
/// When the launcher may still ask QEMU for a screendump: never once DexTor OS has said
/// "frame", never after the window was shown, and after a restart only briefly for an image
/// without signals. Every look of the VM window goes through <see cref="ScreendumpGate"/>.
/// </summary>
public sealed class ScreendumpGateTests
{
    private sealed class CountingScreen(GuestScreen screen = GuestScreen.TextMode)
    {
        public int Reads { get; private set; }

        public GuestScreen Screen { get; set; } = screen;

        public Task<GuestScreen> ReadAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Screen);
        }
    }

    private static async Task LookAsync(ScreendumpGate gate, int times)
    {
        for (var i = 0; i < times; i++) await gate.ReadAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OnceTheGuestHasSaidFrameItsScreenIsNeverDumpedAgain()
    {
        await using var signals = GuestSignals.Unconnected();
        var screen = new CountingScreen();
        var gate = new ScreendumpGate(screen.ReadAsync, () => signals);

        await LookAsync(gate, 2);
        screen.Reads.Should().Be(2, "before the splash the firmware, GRUB and the kernel are looked at");

        signals.Handle("frame");
        await LookAsync(gate, 20);

        screen.Reads.Should().Be(2, "after \"frame\" the Welcome and the storage screen follow, and they are never dumped");
        (await gate.ReadAsync(CancellationToken.None)).Should().Be(GuestScreen.Unknown);
        gate.MayLook.Should().BeFalse();
    }

    [Fact]
    public async Task AFrameHeardOnlyAsAnEventStillStopsTheDumps()
    {
        var screen = new CountingScreen();
        var gate = new ScreendumpGate(screen.ReadAsync, () => null);

        gate.OnSignal(GuestSignal.Frame);
        await LookAsync(gate, 5);

        screen.Reads.Should().Be(0);
    }

    [Fact]
    public async Task AGuestThatHasSpokenIsNotDumpedAfterARestartEither()
    {
        await using var signals = GuestSignals.Unconnected();
        var screen = new CountingScreen();
        var gate = new ScreendumpGate(screen.ReadAsync, () => signals);
        signals.Handle("frame");

        // The session host tells the gate first, then resets the guest's signals.
        gate.Restarted();
        signals.Restart();
        await LookAsync(gate, 10);

        screen.Reads.Should().Be(0, "it says \"frame\" again; its signals decide, not its pixels");
    }

    [Fact]
    public async Task WithoutSignalsTheDumpsStopWhenTheWindowIsRevealed()
    {
        var screen = new CountingScreen();
        var gate = new ScreendumpGate(screen.ReadAsync, () => null);
        await LookAsync(gate, 3);

        gate.Revealed();
        await LookAsync(gate, 20);

        screen.Reads.Should().Be(3, "the boot guard of an image without signals looks at nothing after the reveal");
    }

    [Fact]
    public async Task ThePictureThatOpensTheWindowIsTheLastDump()
    {
        var screen = new CountingScreen(GuestScreen.Blank);
        var gate = new ScreendumpGate(screen.ReadAsync, () => null);
        await LookAsync(gate, 2);

        screen.Screen = GuestScreen.Picture;
        (await gate.ReadAsync(CancellationToken.None)).Should().Be(GuestScreen.Picture);
        await LookAsync(gate, 10);

        screen.Reads.Should().Be(3);
    }

    [Fact]
    public async Task ARestartOfAnImageWithoutSignalsIsLookedAtForTwoMinutesAtMost()
    {
        var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        var screen = new CountingScreen(GuestScreen.TextMode);
        var gate = new ScreendumpGate(screen.ReadAsync, () => null, () => now);
        gate.Revealed();

        gate.Restarted();
        await LookAsync(gate, 2);
        now += ScreendumpGate.RestartLimit - TimeSpan.FromSeconds(1);
        await LookAsync(gate, 1);
        screen.Reads.Should().Be(3, "the reset shows the firmware, GRUB and the kernel under the curtain");

        now += TimeSpan.FromSeconds(1);
        await LookAsync(gate, 10);

        screen.Reads.Should().Be(3, "a restart never opens a long dump window");
        ScreendumpGate.RestartLimit.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task ARestartStopsBeingLookedAtAtItsFirstPicture()
    {
        var screen = new CountingScreen(GuestScreen.Picture);
        var gate = new ScreendumpGate(screen.ReadAsync, () => null);
        gate.Revealed();
        gate.Restarted();

        await LookAsync(gate, 10);

        screen.Reads.Should().Be(1);
    }

    [Fact]
    public async Task EveryRestartHasItsOwnBoundNotOneThatGrows()
    {
        var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        var screen = new CountingScreen(GuestScreen.TextMode);
        var gate = new ScreendumpGate(screen.ReadAsync, () => null, () => now);
        gate.Revealed();

        gate.Restarted();
        now += TimeSpan.FromMinutes(5);
        await LookAsync(gate, 3);
        screen.Reads.Should().Be(0);

        gate.Restarted();
        await LookAsync(gate, 1);
        now += ScreendumpGate.RestartLimit;
        await LookAsync(gate, 3);

        screen.Reads.Should().Be(1);
    }

    private static readonly DateTime Start = new(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ThePlaceholderCurtainLiftsAfterItsHoldWithoutLookingAtTheScreen()
    {
        QemuWindowManager.ShouldLiftCurtain(true, false, Start, Start, GuestScreen.Unknown, framed: true, Start + TimeSpan.FromSeconds(1))
            .Should().BeFalse();
        QemuWindowManager.ShouldLiftCurtain(true, false, Start, Start, GuestScreen.Unknown, framed: true, Start + QemuWindowManager.PlaceholderHold)
            .Should().BeTrue();
        QemuWindowManager.ShouldLiftCurtain(false, false, Start, Start, GuestScreen.Picture, framed: true, Start + TimeSpan.FromHours(1))
            .Should().BeFalse("nothing to lift");
    }

    [Fact]
    public void ARestartCurtainLiftsOnFrameOnAPictureOrAfterItsBound()
    {
        var soon = Start + TimeSpan.FromSeconds(5);
        QemuWindowManager.ShouldLiftCurtain(true, true, Start, Start, GuestScreen.Unknown, framed: false, soon).Should().BeFalse();
        QemuWindowManager.ShouldLiftCurtain(true, true, Start, Start, GuestScreen.Unknown, framed: true, soon).Should().BeTrue();
        QemuWindowManager.ShouldLiftCurtain(true, true, Start, Start, GuestScreen.Picture, framed: false, soon).Should().BeTrue();
        QemuWindowManager.ShouldLiftCurtain(true, true, Start, Start, GuestScreen.Unknown, framed: false, Start + QemuWindowManager.RestartCoverLimit)
            .Should().BeTrue("a guest that never says \"frame\" again is not hidden for good");
        QemuWindowManager.RestartCoverLimit.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(2));
    }
}
