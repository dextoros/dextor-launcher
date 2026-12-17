using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace DexTor.Qemu;

/// <summary>
/// Resolves a path named by the DexTor USB's own metadata to a file that is really on that
/// drive, and opens it without following a link.
/// </summary>
/// <remarks>
/// The stick's data partition is plain NTFS that anyone holding the stick can edit, and
/// <c>device.json</c> on it names the files the launcher opens and hands to QEMU. Checking
/// that the combined path string stays below the drive root says nothing about where the
/// file system leads: a symbolic link, a junction or a mount point in place of
/// <c>DEXTOR\storage</c> or of <c>data.img</c> itself points at a file on the computer, and
/// QEMU would open that file for writing as the guest's disk.
/// <para>
/// So every component below the root is refused when it is a reparse point, the file is
/// opened with <c>FILE_FLAG_OPEN_REPARSE_POINT</c> (a link is then opened itself rather than
/// followed, and refused), and the name the kernel reports for the opened handle must lie
/// below the name it reports for the root. The last check is what holds if a component is
/// swapped between the walk and the open.
/// </para>
/// <para>
/// What this does not do: it cannot stop a program already running as the same Windows user
/// from swapping a file after the check. <see cref="OpenPinned"/> narrows that to nothing for
/// as long as its handle is held - a file that is open without delete sharing can be neither
/// replaced nor renamed, and neither can a directory above it.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public static partial class UsbPathGuard
{
    private const uint FileReadAttributes = 0x0080;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;

    /// <summary>
    /// The full path of <paramref name="relativePath"/> below <paramref name="root"/>, once it
    /// is known to name an ordinary file on the root's own volume.
    /// </summary>
    /// <exception cref="VmPrelaunchException">The path leaves the root, crosses a link, or is not a file.</exception>
    public static string ResolveFile(string root, string? relativePath)
    {
        var resolved = ResolveLexically(root, relativePath);
        using var handle = OpenVerified(Path.GetFullPath(root), resolved, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, attributesOnly: true);
        return resolved;
    }

    /// <summary>
    /// Opens <paramref name="relativePath"/> below <paramref name="root"/> after the same
    /// checks as <see cref="ResolveFile"/>, made on the very handle that is returned.
    /// </summary>
    public static FileStream Open(string root, string? relativePath, FileAccess access, FileShare share)
    {
        var resolved = ResolveLexically(root, relativePath);
        var handle = OpenVerified(Path.GetFullPath(root), resolved, access, share, attributesOnly: false);
        return new FileStream(handle, access, bufferSize: 1024 * 1024);
    }

    /// <summary>
    /// Holds <paramref name="relativePath"/> open for reading, without delete sharing, so
    /// the checked file stays the file at that path until the handle is closed.
    /// </summary>
    /// <param name="shareWrite">True for a file another process is about to open for writing (the storage image).</param>
    public static FileStream OpenPinned(string root, string? relativePath, bool shareWrite) =>
        Open(root, relativePath, FileAccess.Read, shareWrite ? FileShare.ReadWrite : FileShare.Read);

    /// <summary>Whether <paramref name="path"/> exists and is itself a link, junction or mount point.</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ResolveLexically(string root, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || Path.IsPathRooted(relativePath)
            // A colon inside a relative path names an alternate data stream or a device.
            || relativePath.Contains(':', StringComparison.Ordinal))
        {
            throw new VmPrelaunchException("DexTor USB metadata contains an invalid payload path.");
        }

        var fullRoot = Path.GetFullPath(root);
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!resolved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || resolved.Length == prefix.Length)
        {
            throw new VmPrelaunchException("DexTor USB metadata points outside the USB drive.");
        }

        return resolved;
    }

    private static SafeFileHandle OpenVerified(string fullRoot, string resolved, FileAccess access, FileShare share, bool attributesOnly)
    {
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;

        // Every directory between the root and the file, by name. The root itself is where
        // the operator's drive is mounted and is not the stick's to redirect.
        var current = prefix.TrimEnd(Path.DirectorySeparatorChar);
        var segments = resolved[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length - 1; index++)
        {
            current = current + Path.DirectorySeparatorChar + segments[index];
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new VmPrelaunchException($"A DexTor USB file is missing: {Path.GetFileName(resolved)}.");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
            {
                throw LinkRefused(resolved);
            }
        }

        var desiredAccess = attributesOnly
            ? FileReadAttributes
            : ((access & FileAccess.Read) != 0 ? GenericRead : 0) | ((access & FileAccess.Write) != 0 ? GenericWrite : 0);
        var handle = CreateFileW(
            ExtendedPath(resolved),
            desiredAccess,
            (uint)share,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | (attributesOnly ? 0 : FileFlagSequentialScan),
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw error is 2 or 3
                ? new VmPrelaunchException($"A DexTor USB file is missing: {Path.GetFileName(resolved)}.")
                : new VmPrelaunchException(
                    $"A DexTor USB file cannot be opened: {Path.GetFileName(resolved)} (Windows error {error.ToString(CultureInfo.InvariantCulture)}).");
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var information))
            {
                throw Unidentified(resolved);
            }

            if ((information.FileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory)) != 0)
            {
                throw LinkRefused(resolved);
            }

            using var rootHandle = CreateFileW(
                ExtendedPath(fullRoot),
                FileReadAttributes,
                (uint)(FileShare.ReadWrite | FileShare.Delete),
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);
            if (rootHandle.IsInvalid)
            {
                throw Unidentified(resolved);
            }

            var finalRoot = ReadFinalPath(rootHandle) ?? throw Unidentified(resolved);
            var finalFile = ReadFinalPath(handle) ?? throw Unidentified(resolved);
            var finalPrefix = finalRoot.EndsWith('\\') ? finalRoot : finalRoot + "\\";
            if (!finalFile.StartsWith(finalPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw LinkRefused(resolved);
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static VmPrelaunchException LinkRefused(string resolved) =>
        new($"The DexTor USB file {Path.GetFileName(resolved)} is not an ordinary file on the USB drive "
            + "(a link or mount point stands in its path), so DexTor will not open it.");

    private static VmPrelaunchException Unidentified(string resolved) =>
        new($"The DexTor USB file {Path.GetFileName(resolved)} cannot be confirmed to be on the USB drive "
            + $"(Windows error {Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture)}).");

    /// <summary>The <c>\\?\</c> spelling, which Windows neither normalizes nor length-limits.</summary>
    private static string ExtendedPath(string fullPath) =>
        fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? fullPath
        : fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..]
        : @"\\?\" + fullPath;

    private static string? ReadFinalPath(SafeFileHandle handle)
    {
        // FILE_NAME_NORMALIZED | VOLUME_NAME_GUID: the same spelling for the root and the file.
        const uint flags = 0x0 | 0x1;
        var buffer = new char[512];
        var written = GetFinalPathNameByHandleW(handle, ref Unsafe.As<char, ushort>(ref buffer[0]), (uint)buffer.Length, flags);
        if (written >= buffer.Length)
        {
            buffer = new char[written + 1];
            written = GetFinalPathNameByHandleW(handle, ref Unsafe.As<char, ushort>(ref buffer[0]), (uint)buffer.Length, flags);
        }

        return written == 0 || written >= buffer.Length ? null : new string(buffer, 0, (int)written);
    }

    /// <summary><c>BY_HANDLE_FILE_INFORMATION</c>; every field is a <c>DWORD</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformationData
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformationData information);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, ref ushort buffer, uint bufferLength, uint flags);
}
