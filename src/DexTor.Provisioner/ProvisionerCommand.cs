using System.Security.Cryptography;
using System.Text;

using DexTor.Contracts;

namespace DexTor.Provisioner;

/// <summary>
/// The elevated USB creation command, callable from any host executable.
/// </summary>
/// <remarks>
/// <para>
/// It is the whole of what <c>DexTor.Provisioner.exe</c> does, kept in a class so the
/// portable launcher can run it too: the single-file launcher restarts itself elevated
/// with <see cref="ModeArgument"/> instead of shipping a second executable beside it.
/// </para>
/// <para>
/// This process is an administrator, and everything it is handed comes from a launcher
/// that is not - through a folder any program of the same user can write to. So it trusts
/// only what was fixed when the Windows prompt was shown, its command line:
/// </para>
/// <list type="bullet">
/// <item>the request file must hash to <c>--request-sha256</c>, so a request swapped while
/// the prompt was up is refused;</item>
/// <item>the image must carry the release key's signature, checked here
/// (<see cref="VerifiedImage"/>), whatever the request claims;</item>
/// <item>nothing is written to a path from the command line: progress, journal and result go
/// to the launcher's pipe (<see cref="ProvisionerEventPipe"/>).</item>
/// </list>
/// </remarks>
public static class ProvisionerCommand
{
    /// <summary>The first argument that switches a host executable into this command.</summary>
    public const string ModeArgument = "--provision";

    /// <summary>The launcher could not be reached, so nothing was started.</summary>
    public const int NoChannelExitCode = 3;

    /// <summary>A request is a few hundred bytes; anything much larger is not one.</summary>
    internal const int MaxRequestBytes = 64 * 1024;

    public static async Task<int> RunAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var requestPath = GetArgument(args, "--request");
        var requestSha256 = GetArgument(args, "--request-sha256");
        var pipeName = GetArgument(args, "--pipe");
        var execute = args.Contains("--execute", StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(requestPath) || string.IsNullOrWhiteSpace(pipeName))
        {
            return 2;
        }

        // Without the launcher there is nobody to report to, and a disk is not erased
        // unobserved.
        var channel = await ProvisionerEventPipe.ConnectAsync(pipeName).ConfigureAwait(false);
        if (channel is null)
        {
            return NoChannelExitCode;
        }

        // The wizard asks to stop by creating this file: the launcher runs unelevated and
        // cannot signal the elevated process any other way. The provisioner stops at the
        // next cancellation point, releases its volume locks and reports the interruption.
        // Only the file's existence is looked at; it is never opened.
        using var cancellation = new CancellationTokenSource();
        using var cancelWatch = WatchForCancelFile(GetArgument(args, "--cancel"), cancellation);

        var requestId = Guid.Empty;
        // Until the provisioner is handed the request nothing here can have touched a disk.
        var provisioningStarted = false;
        UsbProvisioningResult result;
        try
        {
            var request = ReadRequest(requestPath, requestSha256, digestRequired: execute);
            requestId = request.RequestId;
            provisioningStarted = execute;
            var throttle = new ByteProgressThrottle(TimeSpan.FromMilliseconds(250));
            result = execute
                ? await new HybridUsbProvisioner(
                    new PowerShellPhysicalDiskInventory(),
                    new DiskPartExecutor(),
                    new PhysicalHybridDiskWriter(),
                    stage => channel.Post(Progress(request.RequestId, stage)),
                    bytesChanged: (stage, done, total) =>
                    {
                        if (throttle.ShouldReport(done, total))
                        {
                            channel.Post(Progress(request.RequestId, stage, done, total));
                        }
                    },
                    journal: entry => channel.Post(new UsbProvisioningEvent(request.RequestId, Journal: entry)),
                    // The launcher's backup folder, told from the request's own path.
                    storageBackupRoot: StorageRestorer.BackupRootFor(requestPath))
                    .ExecuteAsync(request, cancellation.Token).ConfigureAwait(false)
                : new UsbProvisioningResult(
                    request.RequestId,
                    UsbProvisioningStatus.Rejected,
                    "The explicit --execute switch is required.",
                    DiskUnchanged: true);
        }
        catch (Exception exception)
        {
            // An exception that escaped the provisioner - its own handlers included - says
            // nothing about the disk; only a failure before it was started is known to be harmless.
            result = new UsbProvisioningResult(requestId, UsbProvisioningStatus.Rejected, exception.Message, DiskUnchanged: !provisioningStarted);
        }

        channel.Post(new UsbProvisioningEvent(result.RequestId, Result: result));
        await channel.DisposeAsync().ConfigureAwait(false);
        return result.Success ? 0 : 1;
    }

    /// <summary>
    /// Reads the request once and checks it is the one the launcher wrote.
    /// </summary>
    /// <remarks>
    /// The launcher puts the SHA-256 of the request file on the command line, and the command
    /// line is fixed when Windows shows its prompt. The bytes are read here a single time,
    /// hashed, and only then parsed - the same bytes, not the file a second time - so a
    /// request replaced while the prompt was on screen cannot choose another disk or image.
    /// </remarks>
    internal static UsbProvisioningRequest ReadRequest(string requestPath, string? expectedSha256, bool digestRequired)
    {
        byte[] bytes;
        using (var stream = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length is 0 or > MaxRequestBytes)
            {
                throw new InvalidOperationException("The provisioning request has an unexpected size.");
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            if (digestRequired)
            {
                throw new InvalidOperationException("The provisioning request is not bound to this start; nothing was changed.");
            }
        }
        else if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The provisioning request changed after it was confirmed; nothing was changed.");
        }

        return UsbProvisioningSerializer.DeserializeRequest(Encoding.UTF8.GetString(bytes))
            ?? throw new InvalidOperationException("The provisioning request is empty.");
    }

    /// <summary>Cancels <paramref name="cancellation"/> once <paramref name="path"/> exists.</summary>
    public static Timer? WatchForCancelFile(string? path, CancellationTokenSource cancellation)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var fullPath = Path.GetFullPath(path);
        return new Timer(_ =>
        {
            if (File.Exists(fullPath))
            {
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            }
        }, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(300));
    }

    /// <summary>
    /// Lets through a byte report a few times a second, and always the last one of a pass.
    /// </summary>
    internal sealed class ByteProgressThrottle(TimeSpan interval)
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private TimeSpan _last = TimeSpan.FromDays(-1);

        internal bool ShouldReport(long done, long total)
        {
            var now = _clock.Elapsed;
            if (done < total && now - _last < interval) return false;
            _last = now;
            return true;
        }
    }

    private static UsbProvisioningEvent Progress(Guid requestId, UsbProvisioningStage stage, long bytesDone = 0, long bytesTotal = 0) =>
        new(requestId, Progress: new UsbProvisioningProgress(requestId, stage, DateTimeOffset.UtcNow, bytesDone, bytesTotal));

    private static string? GetArgument(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }
}
