using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

using DexTor.Contracts;

namespace DexTor.Provisioner;

/// <summary>
/// The provisioner's only way of telling the launcher anything: one pipe, written to.
/// </summary>
/// <remarks>
/// <para>
/// Progress, journal and result used to be files at paths the command line named, inside the
/// user's folder. The process writing them is an administrator, and a folder that needs no
/// rights to write to can hold a link that sends such a write anywhere on the system disk.
/// Nothing is written to a path any more: the launcher creates a pipe before it asks for
/// elevation, the provisioner connects to it and sends lines, and the launcher - with its own,
/// ordinary rights - keeps the journal in its own folder.
/// </para>
/// <para>
/// The pipe's server is the unelevated launcher, so the connection never lets it act as this
/// process (<see cref="TokenImpersonationLevel.Identification"/>), and nothing is ever read
/// from it. Sending never holds up the disk work: lines are queued and written by a
/// background task, of byte progress only the newest waiting report is kept, and a launcher
/// that went away merely ends the reporting.
/// </para>
/// </remarks>
internal sealed class ProvisionerEventPipe : IAsyncDisposable
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private readonly Stream _stream;
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Task _writer;
    private readonly object _order = new();
    private string? _pendingProgress;
    private volatile bool _completed;
    private volatile bool _broken;

    internal ProvisionerEventPipe(Stream stream)
    {
        _stream = stream;
        _writer = Task.Run(WriteLoopAsync);
    }

    /// <summary>Whether <paramref name="name"/> can only be a local pipe's own name.</summary>
    internal static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= 128 }
        && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    /// <summary>Connects to the launcher's pipe; null when there is none to connect to.</summary>
    public static async Task<ProvisionerEventPipe?> ConnectAsync(string? name, TimeSpan? timeout = null)
    {
        if (!IsValidName(name)) return null;
        var client = new NamedPipeClientStream(
            ".", name!, PipeDirection.Out, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync((int)(timeout ?? ConnectTimeout).TotalMilliseconds).ConfigureAwait(false);
            return new ProvisionerEventPipe(client);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    public void Post(UsbProvisioningEvent message)
    {
        if (_completed || _broken) return;
        var line = UsbProvisioningSerializer.SerializeEvent(message);
        if (message.Progress is not null && message.Journal is null && message.Result is null)
        {
            // Only the newest waiting report matters; an older one is simply replaced.
            lock (_order)
            {
                _pendingProgress = line;
            }

            _signal.Release();
            return;
        }

        // A journal line or the result goes out after the progress posted before it: the
        // waiting report takes its place in the queue first, so the result is the last line.
        lock (_order)
        {
            if (_pendingProgress is { } waiting)
            {
                _lines.Enqueue(waiting);
                _pendingProgress = null;
            }

            _lines.Enqueue(line);
        }

        _signal.Release();
    }

    /// <summary>Sends what is still waiting and closes the pipe.</summary>
    public async ValueTask DisposeAsync()
    {
        _completed = true;
        _signal.Release();
        try
        {
            await _writer.WaitAsync(DrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The launcher is not reading; there is nobody left to tell.
        }

        await _stream.DisposeAsync().ConfigureAwait(false);
        _signal.Dispose();
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            while (true)
            {
                await _signal.WaitAsync().ConfigureAwait(false);
                while (TakeNext() is { } line) await WriteLineAsync(line).ConfigureAwait(false);
                if (!_completed) continue;
                // Whatever was posted just before the pipe was completed still goes out.
                while (TakeNext() is { } last) await WriteLineAsync(last).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The launcher closed its end. The disk work goes on to a consistent stop on
            // its own; it only can no longer be reported.
            _broken = true;
        }
    }

    /// <summary>The next line in the order it was posted: queued lines first, then the waiting progress.</summary>
    private string? TakeNext()
    {
        lock (_order)
        {
            if (_lines.TryDequeue(out var line)) return line;
            var progress = _pendingProgress;
            _pendingProgress = null;
            return progress;
        }
    }

    private async Task WriteLineAsync(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _stream.WriteAsync(bytes).ConfigureAwait(false);
        await _stream.FlushAsync().ConfigureAwait(false);
    }
}
