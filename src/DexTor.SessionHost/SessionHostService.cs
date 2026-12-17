using System.ComponentModel;
using System.Text.Json;
using DexTor.Contracts;
using DexTor.Qemu;
using Microsoft.Extensions.Logging;

namespace DexTor.SessionHost;

/// <summary>Where a start has got. The Guest* stages come from what the guest's display shows while its window is still hidden.</summary>
public enum SessionStartStage
{
    CheckingUsb,
    CheckingRuntime,
    LockingStorage,
    StartingQemu,
    ConnectingControlChannel,

    /// <summary>The firmware and the boot loader are on the screen (text mode).</summary>
    GuestFirmware,

    /// <summary>The kernel has the display and the system is loading; nothing to show yet.</summary>
    GuestLoadingSystem,

    /// <summary>DexTor OS has drawn its splash or desktop; its window opens.</summary>
    GuestShowing,

    /// <summary>The guest has taken several minutes without a picture; reported again every few minutes. Not a step.</summary>
    GuestSlow,
    Running
}

public sealed record SessionStartProgress(
    SessionStartStage Stage,
    long BytesDownloaded = 0,
    long? TotalBytes = null,
    double? BytesPerSecond = null,
    TimeSpan? EstimatedRemaining = null);

public interface ISessionHostService
{
    Task StartAsync(string usbPath, IProgress<SessionStartProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Stops and finalizes the session. Never ejects.</summary>
    Task<SessionFinalizationReport> StopAsync(
        IProgress<SessionFinalizationStage>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Stops, finalizes, and then asks Windows to remove the device.</summary>
    Task<SessionFinalizationReport> StopAndEjectAsync(
        IProgress<SessionFinalizationStage>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// A standalone eject after a session has already been stopped. Re-establishes
    /// ownership and revalidates the device rather than trusting an earlier result.
    /// </summary>
    Task<SessionFinalizationReport> EjectAsync(
        string usbPath,
        IProgress<SessionFinalizationStage>? progress = null,
        CancellationToken cancellationToken = default);

    Task EmergencyStopAsync(CancellationToken cancellationToken = default);

    SessionState State { get; }
}

/// <summary>What a start trusts: the key the image must be signed with, and the runtime's pinned files.</summary>
/// <param name="SystemImage">Finds and checks the release signature of the image to boot.</param>
/// <param name="RuntimePins">Null checks the runtime's layout only; the product always pins.</param>
internal sealed record SessionTrust(SystemImageTrust SystemImage, QemuRuntimePins? RuntimePins);

public sealed class SessionHostService : ISessionHostService, IAsyncDisposable
{
    private static readonly Action<ILogger, string, Exception?> LogSessionOwnershipAcquired =
        LoggerMessage.Define<string>(
            LogLevel.Information,
            new EventId(1102, nameof(LogSessionOwnershipAcquired)),
            "Acquired machine-wide DexTor VM session ownership {Fingerprint}.");
    private static readonly Action<ILogger, string, Exception?> LogSessionOwnershipRecovered =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(1103, nameof(LogSessionOwnershipRecovered)),
            "Recovered DexTor VM session ownership {Fingerprint} from a launcher that exited without releasing it.");
    private static readonly Action<ILogger, string, Exception?> LogSessionOwnershipReleased =
        LoggerMessage.Define<string>(
            LogLevel.Information,
            new EventId(1104, nameof(LogSessionOwnershipReleased)),
            "Released DexTor VM session ownership {Fingerprint}.");
    private static readonly Action<ILogger, string, Exception?> LogPreviousSession =
        LoggerMessage.Define<string>(
            LogLevel.Information,
            new EventId(1105, nameof(LogPreviousSession)),
            "Previous DexTor session for this device: {Disposition}.");

    private readonly ILogger<SessionHostService>? _logger;
    private readonly string _runtimeRoot;
    private readonly string _runtimeManifestPath;
    private readonly SessionJournal _journal;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Func<QemuLaunchPlan, QemuJobObject, CancellationToken, IQemuProcess> _startProcess;
    private readonly Func<IQemuProcess, Func<CancellationToken, Task<GuestScreen>>, CancellationToken, VmWindowOptions?, Task<bool>> _revealWindow;
    private readonly bool _realQemu;
    private readonly ShutdownPolicy _policy;
    private readonly IHostVolumeFlusher _flusher;
    private readonly IRemovableDeviceResolver _resolver;
    private readonly IDeviceRemover _remover;
    private readonly SessionTrust _trust;

    private SessionGeneration? _generation;

    /// <summary>
    /// The USB this service last started from, so a standalone eject after the session has
    /// finished still knows which device the operator means.
    /// </summary>
    private string? _lastUsbPath;
    private Task<string>? _standardError;
    private string? _lastQmpError;
    private SessionState _state = SessionState.Idle;

    /// <param name="signatureSource">
    /// Where the release signature of a stick's image is fetched when neither the stick nor
    /// this computer has it (dextoros.com); null never asks the network.
    /// </param>
    public SessionHostService(
        ILogger<SessionHostService>? logger = null,
        string? runtimeRoot = null,
        string? runtimeManifestPath = null,
        string? journalPath = null,
        ISystemImageSignatureSource? signatureSource = null)
        : this(logger, runtimeRoot, runtimeManifestPath, journalPath, startProcess: null,
            trust: new SessionTrust(SystemImageTrust.ForRelease(signatureSource), QemuRuntimePins.Default))
    {
    }

    /// <summary>
    /// Test seam for fault injection around an already-created process, and for the host
    /// adapters.
    /// </summary>
    /// <remarks>
    /// The process seam receives the job the child must belong to, so a substitute cannot
    /// sidestep it by accident; the default is <see cref="QemuProcessLauncher.Launch"/>
    /// and nothing in the product selects anything else. The adapter seams exist so tests
    /// never touch a real volume or a real device — their defaults are the real Windows
    /// adapters, and no substitute is reachable from the product.
    /// </remarks>
    internal SessionHostService(
        ILogger<SessionHostService>? logger,
        string? runtimeRoot,
        string? runtimeManifestPath,
        string? journalPath,
        Func<QemuLaunchPlan, QemuJobObject, CancellationToken, IQemuProcess>? startProcess,
        ShutdownPolicy? policy = null,
        IHostVolumeFlusher? flusher = null,
        IRemovableDeviceResolver? resolver = null,
        IDeviceRemover? remover = null,
        SessionTrust? trust = null)
    {
        // Left out, the product's own trust applies: the release key and the pinned runtime.
        // A test that starts its stand-in QEMU from a fixture stick names its own key and pins.
        _trust = trust ?? new SessionTrust(SystemImageTrust.ForRelease(published: null), QemuRuntimePins.Default);
        _startProcess = startProcess ?? QemuProcessLauncher.Launch;
        // Only a real QEMU has a window to wait for; a substitute process has none.
        _revealWindow = startProcess is null ? QemuWindowManager.RevealWhenDrawingAsync : static (_, _, _, _) => Task.FromResult(true);
        _realQemu = startProcess is null;
        // Likewise only a real QEMU is probed for a faster profile; a substitute is always
        // started the way every computer takes.
        _profiles = startProcess is null ? VmProfileSelector.CreateDefault() : null;
        _policy = policy ?? ShutdownPolicy.Default;
        _flusher = flusher ?? new WindowsVolumeFlusher();
        _resolver = resolver ?? new WindowsRemovableDeviceResolver();
        _remover = remover ?? new WindowsDeviceRemover();
        _logger = logger;
        _runtimeRoot = runtimeRoot ?? ResolveDefaultRuntimeRoot(AppContext.BaseDirectory, DexTorStorage.Runtime);
        _runtimeManifestPath = runtimeManifestPath ?? ResolveDefaultRuntimeManifestPath(_runtimeRoot, AppContext.BaseDirectory);
        _journal = new SessionJournal(
            journalPath
            ?? Path.Combine(DexTorStorage.Root, "session.json"));
    }

    /// <summary>The wizard's language (en, ru, uk), passed to the guest at the next start.</summary>
    public string? GuestLanguage { get; set; }

    /// <summary>The launcher's monitor, for the guest's first mode and the VM window; null leaves QEMU's defaults.</summary>
    public VmDisplay? Display { get; set; }

    /// <summary>The splash the VM window is revealed behind; null shows it directly.</summary>
    public IBootCurtain? BootCurtain { get; set; }

    private volatile bool _showWindowNow;

    /// <summary>Shows the VM window whatever is on it - the operator's choice after a slow start.</summary>
    public void ShowWindowNow() => _showWindowNow = true;

    private GuestSignals? _signals;

    private static async Task CloseSignalsAsync(Task<GuestSignals?> signals)
    {
        try
        {
            if (await signals.ConfigureAwait(false) is { } open) await open.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>The guest's signal channel, or null when it cannot be had - the screendumps then decide alone.</summary>
    private static async Task<GuestSignals?> ConnectSignalsAsync(string pipeName, CancellationToken cancellationToken)
    {
        try
        {
            return await GuestSignals.ConnectAsync(pipeName, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The boot stage a screendump shows, given the stage already reached: text mode is the
    /// firmware and GRUB; QEMU's placeholder or a blank graphics mode after that is the kernel
    /// taking the display; a picture is the splash. Null when it says nothing new.
    /// </summary>
    internal static SessionStartStage? BootStageOf(GuestScreen screen, SessionStartStage reached) => screen switch
    {
        GuestScreen.TextMode => SessionStartStage.GuestFirmware,
        GuestScreen.Blank => SessionStartStage.GuestLoadingSystem,
        GuestScreen.Placeholder when reached >= SessionStartStage.GuestFirmware => SessionStartStage.GuestLoadingSystem,
        GuestScreen.Picture => SessionStartStage.GuestShowing,
        _ => null
    };

    /// <summary>
    /// The POSIX locale for a wizard language - every one of the wizard's sixteen - handed to the
    /// guest as fw_cfg opt/org.dextoros/locale; null for anything else, so the guest keeps its
    /// own default. DexTor OS maps each of these to its own translation.
    /// </summary>
    internal static string? ToGuestLocale(string? language) => language switch
    {
        "en" => "en_US.UTF-8",
        "ru" => "ru_RU.UTF-8",
        "uk" => "uk_UA.UTF-8",
        "de" => "de_DE.UTF-8",
        "es" => "es_ES.UTF-8",
        "fr" => "fr_FR.UTF-8",
        "pt-BR" => "pt_BR.UTF-8",
        "pl" => "pl_PL.UTF-8",
        "tr" => "tr_TR.UTF-8",
        "zh-CN" => "zh_CN.UTF-8",
        "id" => "id_ID.UTF-8",
        "it" => "it_IT.UTF-8",
        "vi" => "vi_VN.UTF-8",
        "hi" => "hi_IN.UTF-8",
        "ja" => "ja_JP.UTF-8",
        "ko" => "ko_KR.UTF-8",
        _ => null
    };

    /// <summary>
    /// The IANA name ("Europe/Berlin") of a Windows time zone ("W. Europe Standard Time"), handed
    /// to the guest as fw_cfg opt/org.dextoros/timezone; null when Windows' zone has none, so
    /// the guest keeps its own. Only the name is passed: the VM clock stays in UTC.
    /// </summary>
    internal static string? ToGuestTimeZone(string? windowsTimeZoneId) =>
        !string.IsNullOrEmpty(windowsTimeZoneId)
        && TimeZoneInfo.TryConvertWindowsIdToIanaId(windowsTimeZoneId, out var ianaId)
        && !string.IsNullOrEmpty(ianaId)
            ? ianaId
            : null;

    /// <summary>
    /// Windows' Num Lock as fw_cfg opt/org.dextoros/numlock: "on" or "off"; null when it could
    /// not be read, so the fw_cfg is left out and DexTor OS keeps its default (on).
    /// </summary>
    internal static string? ToGuestNumLock(bool? numLockOn) => numLockOn switch
    {
        true => "on",
        false => "off",
        null => null
    };

    /// <summary>
    /// The id of the zone Windows is set to now. .NET keeps the local zone for the life of
    /// the process; it is read afresh for every VM start, so a zone changed while the
    /// launcher was open reaches the next session.
    /// </summary>
    private static string CurrentWindowsTimeZoneId()
    {
        TimeZoneInfo.ClearCachedData();
        return TimeZoneInfo.Local.Id;
    }

    public SessionState State => _state;

    public string? LastError => _lastQmpError;

    /// <summary>
    /// The last session ended because DexTor OS shut itself down (QMP SHUTDOWN, guest-shutdown)
    /// and QEMU left on its own: the operator's choice, not a crash. False for a stop asked
    /// from the launcher, a QEMU that died, a panic and a restart loop.
    /// </summary>
    public bool EndedByGuestShutdown { get; private set; }

    private volatile bool _pausedForSpace;

    /// <summary>
    /// QEMU has paused the VM because the stick is full: a write to the sparse data.img found
    /// no room on the NTFS volume. Nothing is lost - the guest never saw the error - and
    /// <see cref="ResumeAfterSpaceFreedAsync"/> carries on once the operator has made room.
    /// </summary>
    /// <remarks>
    /// QEMU's default for -drive is werror=enospc: on ENOSPC it stops the VM, sends
    /// BLOCK_IO_ERROR with nospace=true and then STOP. That is the protection DexTor OS
    /// relies on (its storage has no read-only fallback), so it must not be mistaken for a
    /// hang or a crash, nor be changed to werror=report.
    /// </remarks>
    public bool IsPausedForSpace => _pausedForSpace;

    /// <summary>Lets a VM paused for want of space carry on; false when it could not be asked.</summary>
    public async Task<bool> ResumeAfterSpaceFreedAsync(CancellationToken cancellationToken = default)
    {
        if (!_pausedForSpace || _generation?.Qmp is not { } qmp) return false;
        var response = await qmp.ExecuteAsync("cont", TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        if (!response.Succeeded) return false;
        // Still no room and QEMU pauses again at once, with a new BLOCK_IO_ERROR.
        _pausedForSpace = false;
        if (_loggedSessionId is { } session) VmSessionLog.Note(session, "resumed after the stick ran out of space");
        return true;
    }

    /// <summary>A BLOCK_IO_ERROR that is QEMU pausing the VM for want of space, not a failure.</summary>
    internal static bool IsNoSpacePause(QmpEvent qmpEvent) =>
        string.Equals(qmpEvent.Event, QmpShutdownEvidence.BlockIoErrorEvent, StringComparison.Ordinal)
        && qmpEvent.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } data
        && data.TryGetProperty("nospace", out var nospace) && nospace.ValueKind == System.Text.Json.JsonValueKind.True
        && (!data.TryGetProperty("action", out var action) || string.Equals(action.GetString(), "stop", StringComparison.Ordinal));

    /// <summary>What the journal said about the session before the current one.</summary>
    public PreviousSessionRecord? PreviousSession { get; private set; }

    internal static string ResolveDefaultRuntimeRoot(string applicationBaseDirectory, string runtimeCacheRoot)
    {
        var bundledRuntime = Path.Combine(Path.GetFullPath(applicationBaseDirectory), "runtime", "qemu");
        return File.Exists(Path.Combine(bundledRuntime, "qemu-system-x86_64.exe"))
            && Directory.Exists(Path.Combine(bundledRuntime, "share"))
                ? bundledRuntime
                : Path.Combine(Path.GetFullPath(runtimeCacheRoot), "qemu-11.1.0");
    }

    internal static string ResolveDefaultRuntimeManifestPath(string runtimeRoot, string applicationBaseDirectory)
    {
        var payloadManifest = Path.Combine(Path.GetFullPath(runtimeRoot), "qemu-runtime-files.json");
        return File.Exists(payloadManifest)
            ? payloadManifest
            : Path.Combine(Path.GetFullPath(applicationBaseDirectory), "runtime", "qemu-manifest.json");
    }

    public async Task StartAsync(
        string usbPath,
        IProgress<SessionStartProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await StartCoreAsync(usbPath, progress, forcedProfile: null, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when ((_qemuExitedDuringStart || _guestNeverDrew)
            && _startedProfile is { } refused
            && refused.Name != QemuCompatibilityProfile.Compatible.Name
            && !cancellationToken.IsCancellationRequested)
        {
            // The faster profile passed its probe but QEMU still gave up with the real
            // machine. It is not offered again, and this start goes on with the profile
            // every computer takes instead of ending in an error.
            if (_startedExecutable is { } executable) _profiles?.Refuse(executable, refused);
            await StartCoreAsync(usbPath, progress, QemuCompatibilityProfile.Compatible, cancellationToken).ConfigureAwait(false);
        }
    }

    private static readonly TimeSpan EarlyGuestDeath = TimeSpan.FromMinutes(1);
    private DateTime _runningSinceUtc = DateTime.MinValue;
    private Guid? _loggedSessionId;
    private readonly VmProfileSelector? _profiles;
    private QemuCompatibilityProfile? _startedProfile;
    private string? _startedExecutable;
    private bool _qemuExitedDuringStart;
    private bool _guestNeverDrew;

    /// <summary>The profile the running (or last) session was started with.</summary>
    public string? VmProfileName => _startedProfile?.Name;

    private async Task StartCoreAsync(
        string usbPath,
        IProgress<SessionStartProgress>? progress,
        QemuCompatibilityProfile? forcedProfile,
        CancellationToken cancellationToken)
    {
        _qemuExitedDuringStart = false;
        EndedByGuestShutdown = false;
        if (!_continuingAfterRestart) _restartPending = false;
        _guestNeverDrew = false;
        _loggedSessionId = null;
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        SessionGeneration? generation = null;
        try
        {
            if (_generation?.Process is { HasExited: false })
            {
                throw new InvalidOperationException("A DexTor OS session is already running.");
            }

            progress?.Report(new(SessionStartStage.CheckingUsb));
            var request = BuildStartRequest(usbPath) with
            {
                GuestLocale = ToGuestLocale(GuestLanguage),
                GuestTimeZone = ToGuestTimeZone(CurrentWindowsTimeZoneId()),
                GuestNumLock = ToGuestNumLock(HostKeyboard.NumLockOn()),
                BuildChannel = DexTorBuildInfo.Channel,
                DisplayWidth = Display?.Width,
                DisplayHeight = Display?.Height,
                DisplayScalePercent = Display?.ScalePercent
            };
            _lastUsbPath = usbPath;
            var usbRoot = Path.GetFullPath(usbPath);
            // The image is hashed here and started only when a statement the release key signed
            // describes it. It stays open until QEMU has it, so it cannot be swapped in between.
            using var trustedImage = await _trust.SystemImage.ResolveAsync(usbRoot, request, cancellationToken).ConfigureAwait(false);
            var systemImage = trustedImage.Image;
            progress?.Report(new(SessionStartStage.CheckingRuntime));
            var executable = _trust.RuntimePins is { } pins
                ? VmPrelaunchGate.ValidateRuntime(_runtimeRoot, _runtimeManifestPath, pins)
                : VmPrelaunchGate.ValidateRuntime(_runtimeRoot, _runtimeManifestPath);
            _state = SessionState.StorageLocking;
            progress?.Report(new(SessionStartStage.LockingStorage));

            // Claim ownership of this device's session before touching the image, and keep
            // it for the whole VM lifetime. The exclusive open below stays a probe: QEMU
            // has to open data.img itself, so a held file handle would block the launch.
            var identity = DexTorSessionIdentity.ForDataImage(request.DataImagePath);
            var claim = DexTorSessionLock.TryAcquire(identity);
            var sessionLock = claim.Lock
                ?? throw new VmPrelaunchException(DexTorSessionLock.DescribeRefusal(claim));
            if (_logger is not null)
            {
                LogSessionOwnershipAcquired(_logger, identity.Fingerprint, null);
                if (sessionLock.RecoveredFromAbandonedSession)
                {
                    LogSessionOwnershipRecovered(_logger, identity.Fingerprint, null);
                }
            }

            // Read what the last session left behind, under ownership and before anything
            // replaces it. This is decided by the journal alone: an abandoned mutex says a
            // process died, never what it had written.
            var previous = _journal.ReadPrevious();
            PreviousSession = previous;
            if (_logger is not null)
            {
                LogPreviousSession(_logger, previous.Disposition.ToString(), null);
            }

            // The volume behind the image, captured now. Finalization resolves the device
            // from this rather than from a fresh look at the path, which a drive-letter
            // change could point somewhere else by then.
            var volumeGuidPath = WindowsVolumeFlusher.TryResolveVolumeRoot(request.DataImagePath);

            var job = QemuJobObject.CreateKillOnClose();
            generation = new SessionGeneration(
                request.SessionId,
                request.DataImagePath,
                volumeGuidPath,
                _journal,
                sessionLock,
                job);

            // Runs after ownership, and independently of it: an abandoned mutex never
            // stands in for evidence that no writer is still holding the image.
            using (VmPrelaunchGate.AcquireDataImageLease(request.DataImagePath)) { }

            // Held until this start is over: the storage image checked above - an ordinary
            // file on the stick, not a link to a file of this computer - stays the file at
            // that path until QEMU has opened it. QEMU opens it for writing; this only reads.
            using var dataImagePin = UsbPathGuard.OpenPinned(
                usbRoot, Path.GetRelativePath(usbRoot, request.DataImagePath), shareWrite: true);

            var profile = forcedProfile
                ?? (_profiles is null
                    ? QemuCompatibilityProfile.Compatible
                    : await _profiles.SelectAsync(executable, cancellationToken).ConfigureAwait(false));
            _startedProfile = profile;
            _startedExecutable = executable;
            var plan = QemuLaunchPlanBuilder.Build(executable, systemImage, request, profile, hostAudio: !_realQemu || HostAudio.HasOutput());
            VmSessionLog.Started(request.SessionId, plan.ExecutablePath, plan.Arguments, profile.Name, request.MemoryMiB, request.ProcessorCount);
            _loggedSessionId = request.SessionId;
            _state = SessionState.StartingQemu;
            progress?.Report(new(SessionStartStage.StartingQemu));

            // The dirty record reaches the disk before any writer exists. If it cannot be
            // made durable the session does not start: a writer with no record of itself
            // is precisely what recovery cannot classify afterwards.
            if (!_journal.Write(new SessionJournalEntry(
                    request.SessionId,
                    "running",
                    Error: previous.RequiresCaution
                        ? $"Previous session disposition: {previous.Disposition}."
                        : null)))
            {
                throw new InvalidOperationException(
                    "DexTor could not record the session state durably, so it did not start the virtual machine. "
                    + (_journal.LastError ?? string.Empty));
            }

            // SDL's window counts physical pixels, as VmDisplayPlanner does; otherwise Windows
            // would stretch it on a scaled monitor.
            if (_realQemu) Environment.SetEnvironmentVariable("SDL_WINDOWS_DPI_AWARENESS", "permonitorv2");
            // The job is named in the child's creation attributes, so QEMU is a member
            // from its first instruction.
            var process = _startProcess(plan, job, cancellationToken)
                ?? throw new InvalidOperationException("QEMU could not be started.");
            generation.Process = process;
            _generation = generation;
            // QEMU waits for this pipe before it starts the guest: connected at once.
            _showWindowNow = false;
            _signals = null;
            var signalsTask = _realQemu
                ? ConnectSignalsAsync(QemuLaunchPlanBuilder.ControlPipeName(request.SessionId), cancellationToken)
                : Task.FromResult<GuestSignals?>(null);

            _ = QemuWindowManager.KeepBrandedAsync(process, QemuLaunchPlanBuilder.VmWindowTitle, TimeSpan.FromMilliseconds(250));
            // The window is hidden from its first moment and shown once the guest draws;
            // screendumps can only be asked for once QMP has answered.
            QmpSession? displayChannel = null;
            // What the hidden screen shows is how far the guest has got; the wizard shows it as
            // steps, so the wait before the window opens never looks like a hang.
            var bootStage = SessionStartStage.ConnectingControlChannel;
            // Screendumps go to this session's own folder, readable by this user only; without
            // it no dump is taken at all.
            var dumpFolder = _realQemu ? ScreendumpFiles.CreateSessionFolder(DexTorStorage.Root, Guid.NewGuid()) : null;
            if (_realQemu && dumpFolder is null) VmSessionLog.Note(request.SessionId, "no private folder for screendumps: the screen is not looked at");
            Task<GuestScreen> DumpAsync(CancellationToken token) =>
                displayChannel is { } channel && dumpFolder is { } folder
                    ? GuestDisplay.ReadAsync(channel, folder, token)
                    : Task.FromResult(GuestScreen.Unknown);
            GuestSignals? CurrentSignals() => signalsTask.IsCompletedSuccessfully ? (_signals = signalsTask.Result) : null;
            // Every look at the guest's screen goes through the gate: none once DexTor OS has
            // said "frame", none after the window was shown (see ScreendumpGate).
            var dumps = new ScreendumpGate(DumpAsync, CurrentSignals);
            _ = signalsTask.ContinueWith(
                connected =>
                {
                    if (connected.IsCompletedSuccessfully && connected.Result is { } guest)
                    {
                        guest.Received += dumps.OnSignal;
                        // Each word in the session log, so a missing "desktop" shows there.
                        var sessionId = request.SessionId;
                        var connectedAt = DateTime.UtcNow;
                        guest.Received += signal => VmSessionLog.Note(
                            sessionId, $"guest said \"{signal.ToString().ToLowerInvariant()}\" {(DateTime.UtcNow - connectedAt).TotalSeconds:0} s after QEMU started");
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            _screendumps = dumps;
            async Task<GuestScreen> ReadGuestScreenAsync(CancellationToken token)
            {
                var screen = await dumps.ReadAsync(token).ConfigureAwait(false);
                if (BootStageOf(screen, bootStage) is { } next && next > bootStage)
                {
                    bootStage = next;
                    progress?.Report(new(next));
                }

                return screen;
            }

            var windowOptions = new VmWindowOptions(
                Display,
                BootCurtain,
                CurrentSignals,
                () => _showWindowNow,
                () => progress?.Report(new(SessionStartStage.GuestSlow)),
                dumps.Revealed);
            var reveal = _revealWindow(process, ReadGuestScreenAsync, cancellationToken, windowOptions);
            // A reset in place (QMP RESET; under -no-reboot only one the host asked for) covers
            // the window again until the guest draws. Screens read for that say nothing to the
            // start's progress, which is over by then. A restart from inside DexTor OS ends
            // QEMU instead, and it is started again (RestartAfterGuestResetAsync).
            _signalsTask = signalsTask;
            // A start that carries on after a restart from inside keeps the count: a guest that
            // keeps restarting is a crash, however many QEMUs it took.
            if (!_continuingAfterRestart)
            {
                lock (_recentRestarts)
                {
                    _recentRestarts.Clear();
                    GuestRestarts = 0;
                }
            }

            _coverRestart = _realQemu
                ? () => QemuWindowManager.CoverGuestRestart(process, dumps.ReadAsync, windowOptions)
                : null;
            process.Exited += (_, _) => OnProcessExited(generation);
            process.Exited += (_, _) => _ = CloseSignalsAsync(signalsTask);
            // QEMU has gone, so nothing writes a dump any more: what a stuck delete left of this
            // session, and in %TEMP%, is removed now; a crash or a kill is swept at the next start.
            if (_realQemu) process.Exited += (_, _) => _ = Task.Run(() => ScreendumpFiles.SweepSession(dumpFolder, Path.GetTempPath()));
            _standardError = process.StandardError.ReadToEndAsync(CancellationToken.None);

            progress?.Report(new(SessionStartStage.ConnectingControlChannel));

            // One reader for the whole session, subscribed before anything can be
            // observed, so a SHUTDOWN event arriving just before exit is not lost to a
            // reader started later.
            var qmp = new QmpSession(process.StandardOutput, process.StandardInput);
            qmp.EventReceived += qmpEvent => OnQmpEvent(generation, qmpEvent);
            qmp.Start();
            generation.Qmp = qmp;

            await qmp.HandshakeAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            // QEMU answers on QMP only after it has opened its drives, and it shares neither
            // image for deletion or replacement while it runs. The launcher's own holds end
            // here, so nothing of it keeps the stick busy when the session is stopped or
            // ejected while the guest is still coming up.
            trustedImage.Dispose();
            dataImagePin.Dispose();
            displayChannel = qmp;
            if (process.HasExited)
            {
                throw new InvalidOperationException($"QEMU exited during startup with code {process.ExitCode}.");
            }

            generation.Finalizer = new SessionFinalizer(generation, _policy, _flusher, _resolver, _remover);
            _state = SessionState.Running;
            _pausedForSpace = false;
            _runningSinceUtc = DateTime.UtcNow;
            // The wizard steps aside when it hears "running"; heard before QEMU had a window,
            // it left the operator with nothing on screen for a few seconds.
            if (!await reveal.ConfigureAwait(false) && profile.Name != QemuCompatibilityProfile.Compatible.Name)
            {
                // Hung in the firmware with this CPU profile, as -cpu host did on an Alder
                // Lake: QEMU runs on and would show a black window for ever. The start is
                // redone with the profile every computer takes.
                _guestNeverDrew = true;
                throw new InvalidOperationException($"The guest drew nothing in {QemuWindowManager.DisplayWaitTimeout.TotalSeconds:0} s with the {profile.Name} CPU profile.");
            }

            VmSessionLog.Note(request.SessionId, "running: QMP answered and the guest is drawing");
            progress?.Report(new(SessionStartStage.Running));
            _lastQmpError = null;
        }
        catch (Exception exception)
        {
            // Read before cleanup, which ends the process itself.
            _qemuExitedDuringStart = generation?.Process is { HasExited: true };
            var unconfirmed = await CleanupFailedStartAsync(generation, exception.Message).ConfigureAwait(false);
            var diagnostics = ReadStartupDiagnostics();
            if (_loggedSessionId is { } failedSession)
            {
                VmSessionLog.Note(failedSession, $"start failed: {exception.GetType().Name}: {exception.Message}"
                    + (_qemuExitedDuringStart ? " (QEMU had exited)" : string.Empty)
                    + (string.IsNullOrWhiteSpace(diagnostics) ? string.Empty : $" QEMU: {diagnostics}"));
            }

            _standardError = null;

            // An uncontained writer outranks cancellation: the caller must hear that the
            // device is still claimed, not just that it asked to stop.
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested && unconfirmed is null) throw;
            var message = string.IsNullOrWhiteSpace(diagnostics) ? exception.Message : $"{exception.Message} QEMU: {diagnostics}";
            throw new InvalidOperationException(
                unconfirmed is null
                    ? message
                    : $"{message} {unconfirmed} DexTor is still holding this device because a virtual machine may still be writing to it.",
                exception);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public Task<SessionFinalizationReport> StopAsync(
        IProgress<SessionFinalizationStage>? progress = null,
        CancellationToken cancellationToken = default) =>
        FinalizeAsync(requestEject: false, progress, cancellationToken);

    public Task<SessionFinalizationReport> StopAndEjectAsync(
        IProgress<SessionFinalizationStage>? progress = null,
        CancellationToken cancellationToken = default) =>
        FinalizeAsync(requestEject: true, progress, cancellationToken);

    /// <summary>
    /// The one join point. Every caller lands on the same run for the same generation.
    /// </summary>
    /// <remarks>
    /// Cancellation is split deliberately. A token already cancelled on arrival means the
    /// request was never accepted, so nothing starts. Once accepted, the token only stops
    /// <em>this caller</em> waiting — the run continues, because abandoning a half-finished
    /// shutdown would leave a writer nobody is tracking.
    /// </remarks>
    private async Task<SessionFinalizationReport> FinalizeAsync(
        bool requestEject,
        IProgress<SessionFinalizationStage>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EndPendingRestartAsync().ConfigureAwait(false);

        var generation = _generation;
        if (generation?.Finalizer is null)
        {
            _state = SessionState.SafeToEject;
            var finished = new SessionFinalizationReport(WriterTermination: WriterTerminationResult.Confirmed);

            // Nothing is running, but the caller asked for an eject. Dropping that intent
            // because the session had already finished would silently turn a stop-and-eject
            // into a stop, so it is carried out as a subsequent owned operation.
            return requestEject && _lastUsbPath is { } path
                ? await EjectAsync(path, progress, cancellationToken).ConfigureAwait(false)
                : finished;
        }

        if (progress is not null)
        {
            generation.StageObserver = progress.Report;
        }

        _state = SessionState.Stopping;

        // The lifecycle lock is deliberately not held here: the run awaits process exit,
        // which is delivered by a callback that would need the same lock.
        var run = generation.Finalizer.RunAsync(requestEject);
        var report = await run.WaitAsync(cancellationToken).ConfigureAwait(false);
        await SettleAsync(generation, report).ConfigureAwait(false);

        // The eject may have been asked for after the run had already passed that step.
        // The intent is honoured as a following owned operation rather than dropped.
        if (requestEject
            && report.WriterTermination == WriterTerminationResult.Confirmed
            && report.DeviceRemoval is DeviceRemovalResult.NotRequested
            && _lastUsbPath is { } usbPath)
        {
            var removal = await EjectAsync(usbPath, progress, cancellationToken).ConfigureAwait(false);
            return report with
            {
                DeviceRemoval = removal.DeviceRemoval,
                DeviceRemovalDetail = removal.DeviceRemovalDetail
            };
        }

        return report;
    }

    public async Task<SessionFinalizationReport> EjectAsync(
        string usbPath,
        IProgress<SessionFinalizationStage>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EndPendingRestartAsync().ConfigureAwait(false);

        // A live session finalizes and ejects as one sequence, holding ownership across
        // both. This is the standalone case: nothing is running, so ownership has to be
        // taken again and the device revalidated. An earlier stop result is history, not
        // evidence about the device now.
        if (_generation?.Finalizer is not null)
        {
            return await FinalizeAsync(requestEject: true, progress, cancellationToken).ConfigureAwait(false);
        }

        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dataImagePath = ResolveDataImagePath(usbPath);
            var identity = DexTorSessionIdentity.ForDataImage(dataImagePath);
            var claim = DexTorSessionLock.TryAcquire(identity);
            if (claim.Lock is null)
            {
                return new SessionFinalizationReport(
                    WriterTermination: WriterTerminationResult.Unconfirmed,
                    DeviceRemoval: DeviceRemovalResult.Skipped,
                    DeviceRemovalDetail: DexTorSessionLock.DescribeRefusal(claim));
            }

            using var sessionLock = claim.Lock;
            progress?.Report(SessionFinalizationStage.RequestingRemoval);

            var resolution = _resolver.Resolve(dataImagePath);
            if (!resolution.Resolved || resolution.Target is null)
            {
                return new SessionFinalizationReport(
                    WriterTermination: WriterTerminationResult.Confirmed,
                    DeviceRemoval: DeviceRemovalResult.TargetUnresolved,
                    DeviceRemovalDetail: resolution.Reason);
            }

            var (result, detail) = await _remover
                .RequestRemovalAsync(resolution.Target, cancellationToken)
                .ConfigureAwait(false);
            progress?.Report(SessionFinalizationStage.Completed);
            return new SessionFinalizationReport(
                WriterTermination: WriterTerminationResult.Confirmed,
                DeviceRemoval: result,
                DeviceRemovalDetail: detail);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Publishes the outcome and releases containment, but only when nothing is left
    /// running or in flight.
    /// </summary>
    /// <remarks>
    /// This is the only place ownership is released for a session that started, and it is
    /// reached only from the finalization run. A process-exit callback never gets here on
    /// its own, so it cannot hand the device back while a caller is still stopping it.
    /// A settled failure still releases — a flush that was denied or a removal that was
    /// vetoed leaves no writer behind, so holding the device for ever would be its own
    /// bug. Only an unresolved writer keeps containment.
    /// </remarks>
    private async Task SettleAsync(SessionGeneration generation, SessionFinalizationReport report)
    {
        VmSessionLog.Note(generation.SessionId, $"session ended: guest {report.GuestShutdown}, escalation {report.Escalation}, writer {report.WriterTermination}, flush {report.Flush}");
        if (report.WriterTermination != WriterTerminationResult.Confirmed)
        {
            // Protected: the job and the claim stay, and the state never becomes a
            // success the operator could act on.
            _state = SessionState.Stopping;
            _lastQmpError = report.WriterTerminationDetail ?? _lastQmpError;
            return;
        }

        if (!generation.TryBeginSettle())
        {
            // Another caller of the same run already tore this generation down. They all
            // receive the same report; only one may dispose what backs it.
            _state = SessionState.SafeToEject;
            return;
        }

        if (generation.Qmp is not null)
        {
            await generation.Qmp.DisposeAsync().ConfigureAwait(false);
            generation.Qmp = null;
        }

        generation.CloseUsbHandles();
        generation.DisposeProcessResources();
        _standardError = null;

        if (ReferenceEquals(_generation, generation))
        {
            _generation = null;
        }

        var held = generation.OwnershipHeld;
        generation.ReleaseContainment();
        if (held && _logger is not null)
        {
            LogSessionOwnershipReleased(_logger, generation.SessionId.ToString(), null);
        }

        _state = SessionState.SafeToEject;
    }

    public async Task EmergencyStopAsync(CancellationToken cancellationToken = default)
    {
        const string reason = "The DexTor USB drive was removed while the virtual machine was running.";
        await EndPendingRestartAsync().ConfigureAwait(false);
        _lastQmpError = reason;

        var generation = _generation;
        if (generation?.Finalizer is null)
        {
            // Nothing was running, but the removal itself is worth recording: the next
            // start has to know the device left while DexTor was watching it.
            _journal.Write(new SessionJournalEntry(null, "emergency-usb-removed", Error: reason), durable: false);
            _state = SessionState.SafeToEject;
            return;
        }

        // The device is already gone, so there is nothing to flush or eject — but the
        // writer still has to be contained, and that is the same one operation.
        generation.TerminateJobSafely();
        var report = await generation.Finalizer.RunAsync(requestEject: false).WaitAsync(cancellationToken).ConfigureAwait(false);
        _journal.Write(
            new SessionJournalEntry(generation.SessionId, "emergency-usb-removed", report.ExitCode, reason, report),
            durable: false);
        await SettleAsync(generation, report).ConfigureAwait(false);
        _lastQmpError = reason;
    }

    public async ValueTask DisposeAsync()
    {
        await EndPendingRestartAsync().ConfigureAwait(false);
        var generation = _generation;
        if (generation is not null)
        {
            generation.TerminateJobSafely();
            if (generation.Finalizer is not null)
            {
                var report = await generation.Finalizer.RunAsync(requestEject: false).ConfigureAwait(false);
                await SettleAsync(generation, report).ConfigureAwait(false);
            }
            else
            {
                generation.CloseUsbHandles();
                generation.DisposeProcessResources();
                generation.ReleaseContainment();
                _generation = null;
            }
        }

        _lifecycle.Dispose();
    }

    /// <summary>
    /// QEMU exited on its own. This never releases ownership, disposes the job, marks the
    /// journal or publishes a state — it joins the one finalization run, which does.
    /// </summary>
    private void OnProcessExited(SessionGeneration generation)
    {
        if (!ReferenceEquals(generation, _generation))
        {
            // An old session's writer. It has no say over the session running now.
            return;
        }

        generation.ObserveProcessExit();
        _ = CaptureUnexpectedExitAsync(generation);
    }

    private async Task CaptureUnexpectedExitAsync(SessionGeneration generation)
    {
        string? diagnostics = null;
        try
        {
            diagnostics = FormatQemuDiagnostics(_standardError is null ? null : await _standardError.ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            diagnostics = exception.Message;
        }

        if (!ReferenceEquals(generation, _generation) || generation.Finalizer is null)
        {
            return;
        }

        if (generation.GuestAskedRestart)
        {
            // Before the check below: a stop that began meanwhile is joined there and the
            // restart dropped, but the curtain and the restarting flag are still put away.
            var restart = RestartAfterGuestResetAsync(generation, diagnostics);
            _restartTask = restart;
            await restart.ConfigureAwait(false);
            return;
        }

        if (generation.Finalizer.Started)
        {
            // A stop is already running; it will report the outcome.
            return;
        }

        var ranFor = DateTime.UtcNow - _runningSinceUtc;
        // Shut down from inside DexTor OS: QEMU leaving then is the normal end of a session,
        // not a failure, and it says nothing against the CPU profile.
        if (generation.ObservedShutdown == GuestShutdownEvidence.ObservedGuestInitiated)
        {
            _lastQmpError = null;
            // Set before the finalization run publishes a state, so the launcher reads it
            // together with the end of the session.
            EndedByGuestShutdown = true;
            VmSessionLog.Note(generation.SessionId, $"guest shut down after {ranFor.TotalSeconds:0} s"
                + (string.IsNullOrWhiteSpace(diagnostics) ? string.Empty : $"; QEMU: {diagnostics}"));
        }
        else
        {
            // A guest that dies within a minute of starting, without being asked to stop,
            // points at the CPU profile: the next start does without it.
            if (ranFor < EarlyGuestDeath
                && _startedProfile is { } profile && _startedExecutable is { } executable)
            {
                _profiles?.Refuse(executable, profile);
            }

            _lastQmpError = string.IsNullOrWhiteSpace(diagnostics)
                ? generation.LastError ?? "QEMU closed unexpectedly."
                : diagnostics;
            VmSessionLog.Note(generation.SessionId, $"QEMU closed unexpectedly after {ranFor.TotalSeconds:0} s: {_lastQmpError}");
        }

        var report = await generation.Finalizer.RunAsync(requestEject: false).ConfigureAwait(false);
        await SettleAsync(generation, report).ConfigureAwait(false);
    }

    private Task<GuestSignals?>? _signalsTask;
    private Action? _coverRestart;
    private ScreendumpGate? _screendumps;
    private readonly List<DateTime> _recentRestarts = [];

    /// <summary>
    /// How many restarts within <see cref="RestartLoopWindow"/> make a loop rather than a
    /// restart: a guest that resets that often is crashing, and is stopped and reported.
    /// </summary>
    internal const int RestartLoopLimit = 3;

    internal static readonly TimeSpan RestartLoopWindow = TimeSpan.FromMinutes(1);

    /// <summary>The guest has restarted this many times since the session started.</summary>
    public int GuestRestarts { get; private set; }

    /// <summary>
    /// QEMU reset the guest in place (QMP RESET): the same process, job, ownership and
    /// data.img; only the window is covered until the guest draws again. Under -no-reboot a
    /// restart from inside DexTor OS no longer comes this way (it ends QEMU, see
    /// <see cref="RestartAfterGuestResetAsync"/>); this stays for a reset the host asked for.
    /// </summary>
    /// <remarks>
    /// A guest that resets <see cref="RestartLoopLimit"/> times within
    /// <see cref="RestartLoopWindow"/> is stopped and reported as a crash.
    /// </remarks>
    private void OnGuestRestarted(SessionGeneration generation, QmpEvent qmpEvent)
    {
        var reason = qmpEvent.Data is { ValueKind: System.Text.Json.JsonValueKind.Object } data
            && data.TryGetProperty("reason", out var reasonElement)
            && reasonElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? reasonElement.GetString()
                : null;
        var now = DateTime.UtcNow;
        int recent;
        lock (_recentRestarts)
        {
            GuestRestarts++;
            _recentRestarts.RemoveAll(at => now - at > RestartLoopWindow);
            _recentRestarts.Add(now);
            recent = _recentRestarts.Count;
        }

        VmSessionLog.Note(generation.SessionId, $"guest restarted ({reason ?? "no reason given"}): reset in place, same QEMU and storage claim");
        // The gate learns of the restart first, while a "frame" of the boot that ended still
        // counts: a guest that has spoken once is never looked at again.
        _screendumps?.Restarted();
        // What the guest said belongs to the boot that ended; it says "frame" and "desktop" again.
        if (_signalsTask is { IsCompletedSuccessfully: true, Result: { } signals }) signals.Restart();

        if (recent >= RestartLoopLimit && generation.Finalizer is not null && _state == SessionState.Running)
        {
            var ranFor = now - _runningSinceUtc;
            if (ranFor < EarlyGuestDeath && _startedProfile is { } profile && _startedExecutable is { } executable)
            {
                _profiles?.Refuse(executable, profile);
            }

            _lastQmpError = $"DexTor OS restarted {recent} times within a minute, so it was stopped.";
            VmSessionLog.Note(generation.SessionId, _lastQmpError);
            _ = StopAfterRestartLoopAsync();
            return;
        }

        try
        {
            _coverRestart?.Invoke();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Covering the window is cosmetic; the restart goes on.
        }
    }

    private volatile bool _restartPending;
    private bool _continuingAfterRestart;
    private CancellationTokenSource _restartCancel = new();
    private Task? _restartTask;

    /// <summary>
    /// DexTor OS asked to restart and the launcher is starting it again: the session goes on,
    /// though for these seconds no QEMU runs and <see cref="State"/> passes through the end
    /// of one start and the beginning of the next. The wizard reads this as still running.
    /// </summary>
    public bool IsRestartingGuest => _restartPending;

    /// <summary>
    /// DexTor OS restarted from inside and QEMU, under <c>-no-reboot</c>, has ended. The
    /// session is finalized as any other (flush, ownership released), then started again on
    /// the same stick with the same settings - a new QEMU, a new session id, the storage
    /// claimed afresh - behind the curtain, without telling the operator it stopped.
    /// </summary>
    /// <remarks>
    /// Not when the writer could not be confirmed gone (the device stays contained), when the
    /// operator asked to stop meanwhile, or when the guest has restarted
    /// <see cref="RestartLoopLimit"/> times within <see cref="RestartLoopWindow"/>: that is a
    /// crash (a triple fault reads as guest-reset too) and is reported as one.
    /// </remarks>
    private async Task RestartAfterGuestResetAsync(SessionGeneration generation, string? diagnostics)
    {
        var cancel = _restartCancel.Token;
        try
        {
            if (generation.EndRequested || cancel.IsCancellationRequested)
            {
                // The operator's stop came first: it is finished here, and nothing starts again.
                var stopped = await generation.Finalizer!.RunAsync(requestEject: false).ConfigureAwait(false);
                await SettleAsync(generation, stopped).ConfigureAwait(false);
                return;
            }

            var now = DateTime.UtcNow;
            int recent;
            lock (_recentRestarts)
            {
                GuestRestarts++;
                _recentRestarts.RemoveAll(at => now - at > RestartLoopWindow);
                _recentRestarts.Add(now);
                recent = _recentRestarts.Count;
            }

            var ranFor = now - _runningSinceUtc;
            VmSessionLog.Note(generation.SessionId, $"guest restarted after {ranFor.TotalSeconds:0} s: QEMU ended, the launcher starts it again"
                + (string.IsNullOrWhiteSpace(diagnostics) ? string.Empty : $"; QEMU: {diagnostics}"));
            var report = await generation.Finalizer!.RunAsync(requestEject: false).ConfigureAwait(false);
            await SettleAsync(generation, report).ConfigureAwait(false);
            if (_state != SessionState.SafeToEject || generation.EndRequested || cancel.IsCancellationRequested) return;

            if (recent >= RestartLoopLimit)
            {
                if (ranFor < EarlyGuestDeath && _startedProfile is { } profile && _startedExecutable is { } executable)
                {
                    _profiles?.Refuse(executable, profile);
                }

                _lastQmpError = $"DexTor OS restarted {recent} times within a minute, so it was stopped.";
                VmSessionLog.Note(generation.SessionId, _lastQmpError);
                return;
            }

            if (_lastUsbPath is not { } usbPath) return;
            _continuingAfterRestart = true;
            await StartAsync(usbPath, progress: null, cancel).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException
            or VmPrelaunchException or OperationCanceledException or TimeoutException)
        {
            if (!cancel.IsCancellationRequested)
            {
                _lastQmpError = $"DexTor OS restarted but could not be started again: {exception.Message}";
                VmSessionLog.Note(generation.SessionId, _lastQmpError);
            }
        }
        finally
        {
            _continuingAfterRestart = false;
            _restartPending = false;
            if (_state != SessionState.Running)
            {
                try { BootCurtain?.Uncover(); }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    /// <summary>
    /// A stop, an eject or the stick's removal ends a restart in progress - asked, or about to be
    /// asked by a SHUTDOWN guest-reset still on its way: nothing is started again.
    /// </summary>
    private void CancelPendingRestart()
    {
        if (_generation is { } current) current.EndRequested = true;
        _restartPending = false;
        _restartCancel.Cancel();
    }

    /// <summary>
    /// Ends a restart in progress and waits until it has unwound - a new QEMU it had begun to
    /// start is gone again - so what is reported next is about a settled session.
    /// </summary>
    private async Task EndPendingRestartAsync()
    {
        CancelPendingRestart();
        if (_restartTask is { IsCompleted: false } restart)
        {
            try
            {
                await restart.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException)
            {
                // The restart records its own outcome.
            }
        }
    }

    private async Task StopAfterRestartLoopAsync()
    {
        try
        {
            await FinalizeAsync(requestEject: false, progress: null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException)
        {
            // The finalization run records its own outcome; the launcher sees the state.
        }
    }

    private void OnQmpEvent(SessionGeneration generation, QmpEvent qmpEvent)
    {
        if (!ReferenceEquals(generation, _generation))
        {
            // A late event from a finished session. Recording it would let an old run
            // change what the current one reports.
            return;
        }

        generation.Observe(qmpEvent);

        if (QmpShutdownEvidence.IsGuestRestart(qmpEvent))
        {
            // -no-reboot: QEMU ends right after this, and the launcher starts it again once it
            // has (RestartAfterGuestResetAsync). From now on the session is restarting, not
            // ending, and the curtain covers the screen until the new boot draws.
            if (generation.EndRequested || generation.Finalizer is not { Started: false })
            {
                // A stop is under way, or the start never finished: the session ends as it is.
                VmSessionLog.Note(generation.SessionId, "guest asked to restart while the session was ending: not started again");
                return;
            }

            _restartCancel = new CancellationTokenSource();
            generation.GuestAskedRestart = true;
            _restartPending = true;
            VmSessionLog.Note(generation.SessionId, "guest asked to restart (SHUTDOWN guest-reset): QEMU ends and is started again");
            try
            {
                if (BootCurtain is { } curtain && Display is { } display) curtain.Cover(display);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Covering the screen is cosmetic; the restart goes on.
            }

            return;
        }

        if (string.Equals(qmpEvent.Event, QmpShutdownEvidence.ResetEvent, StringComparison.Ordinal))
        {
            OnGuestRestarted(generation, qmpEvent);
            return;
        }

        if (IsNoSpacePause(qmpEvent))
        {
            if (!_pausedForSpace && _loggedSessionId is { } session) VmSessionLog.Note(session, "paused: the stick is full (BLOCK_IO_ERROR nospace)");
            _pausedForSpace = true;
            return;
        }

        if (string.Equals(qmpEvent.Event, "RESUME", StringComparison.Ordinal))
        {
            _pausedForSpace = false;
            return;
        }

        if (string.Equals(qmpEvent.Event, QmpShutdownEvidence.BlockIoErrorEvent, StringComparison.Ordinal))
        {
            var detail = qmpEvent.Data is { } data && data.TryGetProperty("reason", out var reason)
                ? $"QEMU storage error: {reason.GetString()}"
                : "QEMU reported a storage I/O error.";
            generation.LastError = detail;
            _lastQmpError = detail;
        }
    }

    /// <summary>
    /// Unwinds a start that failed, and reports whether the writer is provably gone.
    /// </summary>
    /// <remarks>
    /// Ownership is released only when termination is confirmed. A QEMU that may still be
    /// alive is a writer on <c>data.img</c>, and handing the device back while that is
    /// unknown is exactly how a second writer starts.
    /// </remarks>
    private async Task<string?> CleanupFailedStartAsync(SessionGeneration? generation, string error)
    {
        if (generation is null)
        {
            return null;
        }

        string? unconfirmed = null;
        var process = generation.Process;

        // Terminate the job unconditionally. A child may exist even when this service
        // never received its handle — a launcher seam that threw after creating one, for
        // instance — and the job is the only thing that knows about it either way.
        generation.TerminateJobSafely();

        if (process is not null)
        {
            try
            {
                if (!process.WaitForExit(_policy.TerminateTimeout))
                {
                    unconfirmed = "QEMU did not exit after it was terminated.";
                }
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
            {
                unconfirmed = $"QEMU could not be confirmed terminated: {exception.Message}";
            }
        }

        if (unconfirmed is null)
        {
            // A terminate call is not evidence; an empty job is. Give the kernel a bounded
            // moment to reap what it was asked to kill before deciding.
            var deadline = DateTime.UtcNow + _policy.TerminateTimeout;
            while (true)
            {
                try
                {
                    var remaining = generation.RemainingJobMembers();
                    if (remaining == 0)
                    {
                        break;
                    }

                    if (DateTime.UtcNow >= deadline)
                    {
                        unconfirmed = $"{remaining} process(es) of this session are still running.";
                        break;
                    }
                }
                catch (Win32Exception exception)
                {
                    unconfirmed = $"The session job could not be queried: {exception.Message}";
                    break;
                }

                Thread.Sleep(25);
            }
        }

        _journal.Write(
            new SessionJournalEntry(
                generation.SessionId,
                "start-failed",
                unconfirmed is null && process is { HasExited: true } ? TryExitCode(process) : null,
                unconfirmed is null ? error : $"{error} {unconfirmed}"),
            durable: false);

        if (generation.Qmp is not null)
        {
            await generation.Qmp.DisposeAsync().ConfigureAwait(false);
            generation.Qmp = null;
        }

        if (unconfirmed is not null)
        {
            // Keep the process handle, the job and the claim: all three are what a later
            // stop attempt, and the next launcher, have to go on.
            _state = SessionState.Idle;
            return unconfirmed;
        }

        generation.CloseUsbHandles();
        generation.DisposeProcessResources();
        generation.ReleaseContainment();
        if (ReferenceEquals(_generation, generation))
        {
            _generation = null;
        }

        _state = SessionState.Idle;
        return null;
    }

    private static int? TryExitCode(IQemuProcess process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// What <c>device.json</c> on the stick says about it. Everything here is a claim made by
    /// an unprotected file: the paths are resolved through <see cref="UsbPathGuard"/> before
    /// anything is opened, and the hash only chooses which copy of the image is checked -
    /// whether that image may be started is <see cref="SystemImageTrust"/>'s decision.
    /// </summary>
    internal static SessionStartRequest BuildStartRequest(string usbPath)
    {
        var root = Path.GetFullPath(usbPath);
        using var document = ReadDeviceMetadata(root);
        var metadata = document.RootElement;
        var expectedHash = metadata.GetProperty("systemImageSha256").GetString() ?? string.Empty;
        var usbSystem = UsbPathGuard.ResolveFile(root, metadata.GetProperty("systemImagePath").GetString());
        var dataImage = UsbPathGuard.ResolveFile(root, metadata.GetProperty("dataImagePath").GetString());
        var requestId = metadata.TryGetProperty("requestId", out var requestIdElement)
            && requestIdElement.ValueKind == JsonValueKind.String
                ? requestIdElement.GetString()
                : null;
        var (memoryMiB, processors) = VmResources.ForThisComputer();
        // The copy in this computer's cache, when it is the same image, is chosen where the
        // image is verified; the request names the stick's own.
        return new SessionStartRequest(Guid.NewGuid(), usbSystem, usbSystem, dataImage, expectedHash, memoryMiB, processors, requestId);
    }

    /// <summary>The stick's storage image, for an eject: an ordinary file on the stick or nothing.</summary>
    private static string ResolveDataImagePath(string usbPath)
    {
        var root = Path.GetFullPath(usbPath);
        using var document = ReadDeviceMetadata(root);
        return UsbPathGuard.ResolveFile(root, document.RootElement.GetProperty("dataImagePath").GetString());
    }

    private static JsonDocument ReadDeviceMetadata(string root)
    {
        const string relativePath = @"DEXTOR\metadata\device.json";
        if (!File.Exists(Path.Combine(root, relativePath))) throw new InvalidOperationException("DexTor USB metadata is missing.");
        JsonDocument document;
        using (var stream = UsbPathGuard.Open(root, relativePath, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > MaxDeviceMetadataBytes) throw new InvalidOperationException("DexTor USB metadata is invalid.");
            document = JsonDocument.Parse(stream);
        }

        try
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("state", out var state)
                || state.ValueKind != JsonValueKind.String
                || !string.Equals(state.GetString(), "ready", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("DexTor USB has not passed final verification.");
            }

            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    /// <summary>device.json is a few hundred bytes; anything far larger is not one.</summary>
    private const long MaxDeviceMetadataBytes = 1024 * 1024;

    internal static bool IsUnexpectedStopEvent(string eventName) =>
        string.Equals(eventName, QmpShutdownEvidence.StopEvent, StringComparison.Ordinal)
        || string.Equals(eventName, QmpShutdownEvidence.PanicEvent, StringComparison.Ordinal);

    private string? ReadStartupDiagnostics()
    {
        try
        {
            return FormatQemuDiagnostics(_standardError?.GetAwaiter().GetResult());
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    internal static string? FormatQemuDiagnostics(string? standardError)
    {
        var text = standardError?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Warnings are not the reason QEMU stopped. "host doesn't support requested
        // feature: CPUID...svm" is printed on every start under WHPX and used to be reported
        // as "the CPU profile is not supported" - after a guest had simply been shut down.
        var meaningfulLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(line => !line.Contains("warning:", StringComparison.OrdinalIgnoreCase));
        if (meaningfulLine is null) return null;
        return meaningfulLine.Length <= 400 ? meaningfulLine : meaningfulLine[..400];
    }
}
