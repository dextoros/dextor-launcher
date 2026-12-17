namespace DexTor.SessionHost;

/// <summary>
/// Decides, for one QEMU process, whether the launcher may look at the guest's screen - ask
/// QEMU for a screendump - at all. Every look of the VM window goes through it.
/// </summary>
/// <remarks>
/// <para>
/// A screendump is the whole picture, written to disk by QEMU. Up to 0.1.46 the boot guard took
/// one every 150-400 ms until DexTor OS said "desktop", for up to 30 minutes: the storage
/// password screen, and - with an image that never says "desktop" - the session itself,
/// recovery phrase included, went to %TEMP% several times a second.
/// </para>
/// <para>
/// Looks are now allowed only while nothing private can be on the screen:
/// </para>
/// <list type="bullet">
/// <item>Never once DexTor OS has said "frame" over its signal channel, in this boot or an
/// earlier one of the same session: it speaks the protocol, so its own signals decide, and
/// "frame" comes with the splash, before the Welcome and storage screens.</item>
/// <item>Never after the window was revealed, or a look found a picture: an image that does not
/// speak the protocol shows its splash first, and the looks stop there.</item>
/// <item>After a restart, only for an image that has never said "frame", until its first
/// picture, and at most <see cref="RestartLimit"/>: the window is covered from the reset to
/// the splash, so what is looked at is the firmware, GRUB and the kernel.</item>
/// </list>
/// <para>
/// So the looks that remain are those of the first boot up to DexTor OS's splash - the
/// firmware's and GRUB's text, black, QEMU's own placeholder - which tell the launcher that the
/// guest is alive and when to open the window.
/// </para>
/// </remarks>
internal sealed class ScreendumpGate
{
    /// <summary>The longest the screen is looked at after a restart of an image without signals.</summary>
    internal static readonly TimeSpan RestartLimit = TimeSpan.FromMinutes(2);

    private readonly Func<CancellationToken, Task<GuestScreen>> _read;
    private readonly Func<GuestSignals?> _signals;
    private readonly Func<DateTime> _clock;
    private readonly Lock _gate = new();
    private bool _guestSpeaks;
    private bool _pictureSeen;
    private DateTime? _restartedAt;

    /// <param name="read">The actual look: a screendump.</param>
    /// <param name="signals">DexTor OS's signals once connected, else null.</param>
    /// <param name="clock">Tests only: the time.</param>
    internal ScreendumpGate(
        Func<CancellationToken, Task<GuestScreen>> read,
        Func<GuestSignals?> signals,
        Func<DateTime>? clock = null)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _signals = signals ?? throw new ArgumentNullException(nameof(signals));
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Whether a look is allowed now.</summary>
    internal bool MayLook
    {
        get
        {
            lock (_gate)
            {
                NoteSignals();
                if (_guestSpeaks || _pictureSeen) return false;
                return _restartedAt is not { } restarted || _clock() - restarted < RestartLimit;
            }
        }
    }

    /// <summary>The guest's screen, or <see cref="GuestScreen.Unknown"/> without a look when none is allowed.</summary>
    internal async Task<GuestScreen> ReadAsync(CancellationToken cancellationToken)
    {
        if (!MayLook) return GuestScreen.Unknown;
        var screen = await _read(cancellationToken).ConfigureAwait(false);
        if (screen == GuestScreen.Picture)
        {
            lock (_gate) _pictureSeen = true;
        }

        return screen;
    }

    /// <summary>A signal from DexTor OS, as it arrives.</summary>
    internal void OnSignal(GuestSignal signal)
    {
        lock (_gate) _guestSpeaks = true;
    }

    /// <summary>The window has been shown - on a signal, a picture or the operator's asking: no more looks in this boot.</summary>
    internal void Revealed()
    {
        lock (_gate)
        {
            NoteSignals();
            _pictureSeen = true;
        }
    }

    /// <summary>
    /// The guest restarted. Called before its signals are reset, so a "frame" of the boot that
    /// ended still counts.
    /// </summary>
    internal void Restarted()
    {
        lock (_gate)
        {
            NoteSignals();
            _pictureSeen = false;
            _restartedAt = _clock();
        }
    }

    private void NoteSignals()
    {
        if (_signals() is { FrameReady: true }) _guestSpeaks = true;
    }
}
