using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace DexTor.Provisioner;

/// <summary>
/// A diskpart script in a folder that only administrators can write to.
/// </summary>
/// <remarks>
/// <para>
/// diskpart takes its commands from a file. That file used to be written to <c>%TEMP%</c>,
/// which for an elevated process is still the user's own temporary folder: any program of
/// that user could replace the script between its creation and diskpart reading it, and
/// diskpart - running as administrator - would then clean whatever disk the replacement
/// named.
/// </para>
/// <para>
/// The script now goes into a new folder under <c>%SystemRoot%\Temp</c> whose access list is
/// set at creation, not inherited: administrators and the system, nobody else. The folder's
/// name is random, so it cannot be prepared in advance, and every folder above it belongs to
/// Windows, so no part of the path can be swapped for a link without administrator rights.
/// Both are removed when the script has run.
/// </para>
/// </remarks>
internal sealed class ProtectedScriptFile : IDisposable
{
    private readonly string _directory;

    private ProtectedScriptFile(string directory, string path)
    {
        _directory = directory;
        Path = path;
    }

    /// <summary>The script's full path, for diskpart's <c>/s</c>.</summary>
    public string Path { get; }

    /// <summary><c>%SystemRoot%\Temp</c>: not the temporary folder of whoever is signed in.</summary>
    internal static string DefaultBaseDirectory =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");

    /// <param name="baseDirectory">Tests only; the product always uses <see cref="DefaultBaseDirectory"/>.</param>
    /// <param name="additionalOwner">Tests only: an account that also gets access, so a test without administrator rights can run.</param>
    public static ProtectedScriptFile Create(
        string script,
        string? baseDirectory = null,
        SecurityIdentifier? additionalOwner = null)
    {
        ArgumentNullException.ThrowIfNull(script);
        baseDirectory ??= DefaultBaseDirectory;
        var directory = System.IO.Path.Combine(baseDirectory, $"dextor-{Guid.NewGuid():N}");
        if (Directory.Exists(directory) || File.Exists(directory))
        {
            throw new IOException("The folder for the diskpart script already exists.");
        }

        var security = new DirectorySecurity();
        // Protected: nothing is inherited from the folder above, whatever that grants.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var account in AllowedAccounts(additionalOwner))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                account, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        security.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, "script.txt");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(script));
                stream.Flush(flushToDisk: true);
            }

            return new ProtectedScriptFile(directory, path);
        }
        catch
        {
            TryDelete(directory);
            throw;
        }
    }

    /// <summary>Who may touch the folder: administrators and the system, and nobody else.</summary>
    internal static IReadOnlyList<SecurityIdentifier> AllowedAccounts(SecurityIdentifier? additionalOwner = null)
    {
        var accounts = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new(WellKnownSidType.LocalSystemSid, null)
        };
        if (additionalOwner is not null) accounts.Add(additionalOwner);
        return accounts;
    }

    public void Dispose() => TryDelete(_directory);

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A stale command file holds no secrets and is never read again.
        }
    }
}
