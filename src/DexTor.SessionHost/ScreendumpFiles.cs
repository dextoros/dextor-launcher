using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using DexTor.Contracts;

namespace DexTor.SessionHost;

/// <summary>What one sweep of screendump files removed, and what it could not.</summary>
internal sealed record ScreendumpSweepReport(int FilesRemoved, int FilesLeft);

/// <summary>
/// Where QEMU's screendumps are written, and how they are removed again.
/// </summary>
/// <remarks>
/// <para>
/// A screendump is the guest's whole framebuffer, uncompressed. Up to 0.1.46 every one went to
/// <c>%TEMP%\dextor-display-&lt;guid&gt;.ppm</c> and was deleted once read, with a failed delete
/// ignored: a dump QEMU wrote after a QMP timeout, one an antivirus scanner or the search
/// indexer held open, and any dump of a session that was killed or lost power stayed in %TEMP%.
/// </para>
/// <para>
/// Dumps now go into a folder of their own per session, <c>%LOCALAPPDATA%\DexTor\display\&lt;session&gt;</c>,
/// whose access list is set when it is made and inherits nothing: only the signed-in user (QEMU
/// runs as that user). A delete that fails is tried again, a dump QEMU may still be writing is
/// deleted only once QEMU has replied, and what is left anyway - of a crash, a kill or a power
/// loss - is swept at the launcher's start and when the session ends, from that folder and from
/// %TEMP%, where earlier launchers wrote.
/// </para>
/// <para>
/// A named pipe would keep the picture out of the file system altogether, and the C runtime's
/// <c>open()</c> that QEMU uses does open a pipe with QEMU's flags. It is not used: QEMU writes
/// the dump from its main loop with the big lock held, so a reader that stalls would freeze the
/// guest - with its storage open - and that could not be tested against the real QEMU here.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public static class ScreendumpFiles
{
    /// <summary>The folder under the DexTor root that holds the per-session folders.</summary>
    internal const string FolderName = "display";

    /// <summary>The name every screendump has, now and in earlier launchers.</summary>
    internal const string FilePattern = "dextor-display-*.ppm";

    /// <summary>A fresh file name for one screendump.</summary>
    internal static string NewFileName() => $"dextor-display-{Guid.NewGuid():N}.ppm";

    /// <summary><c>%LOCALAPPDATA%\DexTor\display</c> under <paramref name="root"/>.</summary>
    internal static string DisplayRoot(string root) => Path.Combine(root, FolderName);

    /// <summary>The folder of one session - one QEMU process: a start redone with another CPU profile gets its own.</summary>
    internal static string SessionFolder(string root, Guid sessionId) =>
        Path.Combine(DisplayRoot(root), sessionId.ToString("N"));

    /// <summary>
    /// Makes the session's folder - and the display folder above it - readable and writable
    /// only by the current user, or null when that cannot be done: then no dump is taken.
    /// </summary>
    internal static string? CreateSessionFolder(string root, Guid sessionId)
    {
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user is null) return null;
            CreatePrivate(DisplayRoot(root), user);
            var folder = SessionFolder(root, sessionId);
            CreatePrivate(folder, user);
            return folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or IdentityNotMappedException)
        {
            return null;
        }
    }

    /// <summary>The access list of a dump folder: the current user, nothing inherited.</summary>
    internal static DirectorySecurity PrivateSecurity(SecurityIdentifier user)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static void CreatePrivate(string path, SecurityIdentifier user)
    {
        var security = PrivateSecurity(user);
        if (!Directory.Exists(path))
        {
            security.CreateDirectory(path);
        }

        // Made before, by an earlier launcher or between the check and the create: the list
        // is set again, so the folder is never left with what it inherited.
        new DirectoryInfo(path).SetAccessControl(security);
    }

    /// <summary>Deletes one file; true when it is gone, also when it was never there.</summary>
    internal static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The waits between delete attempts: about half a minute in all.</summary>
    internal static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15)
    ];

    /// <summary>
    /// Deletes a file, trying again while something - a scanner, the indexer - still holds it;
    /// false when it is still there after the last try, and the next sweep takes it.
    /// </summary>
    internal static async Task<bool> DeleteWithRetryAsync(string path, IReadOnlyList<TimeSpan>? delays = null)
    {
        delays ??= RetryDelays;
        if (TryDelete(path)) return true;
        foreach (var delay in delays)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (TryDelete(path)) return true;
        }

        return false;
    }

    /// <summary>
    /// Removes every screendump left behind: in <paramref name="tempPath"/> (where launchers up
    /// to 0.1.46 wrote them) and in every session folder under <paramref name="root"/>, and the
    /// session folders that are empty then.
    /// </summary>
    /// <remarks>
    /// Run at the launcher's start, when - one launcher at a time - no session of ours runs, and
    /// at the end of a session, when its QEMU has gone.
    /// </remarks>
    internal static ScreendumpSweepReport Sweep(string? root, string? tempPath)
    {
        var tally = new Tally();
        if (!string.IsNullOrWhiteSpace(tempPath)) tally.RemoveDumps(tempPath);
        if (!string.IsNullOrWhiteSpace(root))
        {
            var display = DisplayRoot(root);
            tally.RemoveDumps(display);
            foreach (var folder in SafeDirectories(display)) tally.RemoveFolder(folder);
        }

        return tally.Report;
    }

    /// <summary>
    /// Removes what one session left: its own folder, and the dumps in <paramref name="tempPath"/>.
    /// Other sessions' folders are left alone - a start redone with another CPU profile may be
    /// looking at its screen already.
    /// </summary>
    internal static ScreendumpSweepReport SweepSession(string? folder, string? tempPath)
    {
        var tally = new Tally();
        if (!string.IsNullOrWhiteSpace(tempPath)) tally.RemoveDumps(tempPath);
        if (!string.IsNullOrWhiteSpace(folder)) tally.RemoveFolder(folder);
        return tally.Report;
    }

    private sealed class Tally
    {
        private int _removed;
        private int _left;

        internal ScreendumpSweepReport Report => new(_removed, _left);

        internal void RemoveDumps(string directory)
        {
            foreach (var file in SafeFiles(directory))
            {
                if (TryDelete(file)) _removed++;
                else _left++;
            }
        }

        /// <summary>The dumps in a session folder, then the folder once it is empty.</summary>
        internal void RemoveFolder(string folder)
        {
            RemoveDumps(folder);
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Still in use; the next sweep takes it.
            }
        }
    }

    private static string[] SafeFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetFiles(directory, FilePattern, SearchOption.TopDirectoryOnly) : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string[] SafeDirectories(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly) : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The DexTor root and %TEMP% of this launcher, swept at its start.</summary>
    public static void SweepAtStart() => _ = Sweep(DexTorStorage.Root, Path.GetTempPath());
}
