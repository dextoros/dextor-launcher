using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

using DexTor.Contracts;

namespace DexTor.Launcher;

/// <summary>
/// The launcher's end of the pipe the elevated USB provisioner reports through.
/// </summary>
/// <remarks>
/// <para>
/// The provisioner runs as administrator and used to write its progress, journal and result
/// as files into this user's folder. An administrator's write into a folder that needs no
/// rights to plant a link in can be led anywhere, so it writes no such file any more: it
/// sends lines here, and the launcher keeps the journal itself.
/// </para>
/// <para>
/// The pipe exists before elevation is asked for, has one instance only - nobody else can
/// offer a second pipe under this name - and a name with 128 random bits. It is open to this
/// user and to administrators (the elevated copy may run as another account whose password
/// was typed into the prompt), never over the network, and only ever read from. What arrives
/// is display data and is treated as such.
/// </para>
/// </remarks>
internal sealed class ProvisionerPipeServer : IAsyncDisposable
{
    /// <summary>Longer than any line the provisioner sends; a longer one is dropped.</summary>
    internal const int MaxLineLength = 256 * 1024;

    private readonly NamedPipeServerStream _stream;

    private ProvisionerPipeServer(string name, NamedPipeServerStream stream)
    {
        Name = name;
        _stream = stream;
    }

    /// <summary>The pipe's name, as the provisioner's command line carries it.</summary>
    public string Name { get; }

    public static ProvisionerPipeServer Create(Guid requestId)
    {
        var name = $"dextor-provision-{requestId:N}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
        var security = new PipeSecurity();
        using (var identity = WindowsIdentity.GetCurrent())
        {
            security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        // One instance: with it the pipe is created "first instance only", so a pipe of this
        // name that somebody else already made is an error here, not something to join.
        var stream = NamedPipeServerStreamAcl.Create(
            name,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 64 * 1024,
            outBufferSize: 0,
            security);
        return new ProvisionerPipeServer(name, stream);
    }

    /// <summary>
    /// Waits for the provisioner and hands on every event it sends, until it closes its end.
    /// </summary>
    public async Task ReadEventsAsync(Action<UsbProvisioningEvent> onEvent, CancellationToken cancellationToken)
    {
        await _stream.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length is 0 or > MaxLineLength) continue;
            UsbProvisioningEvent? message;
            try
            {
                message = UsbProvisioningSerializer.DeserializeEvent(line);
            }
            catch (JsonException)
            {
                continue;
            }

            if (message is not null) onEvent(message);
        }
    }

    /// <summary>Who may open the pipe, as Windows reports it.</summary>
    internal IReadOnlyList<PipeAccessRule> GetAccessRules() =>
        _stream.GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}
