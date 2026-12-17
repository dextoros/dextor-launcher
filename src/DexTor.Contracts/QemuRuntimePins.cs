using System.Security.Cryptography;
using System.Text.Json;

namespace DexTor.Contracts;

/// <summary>One file of the QEMU runtime: where it is, how long it is and what it hashes to.</summary>
public sealed record QemuRuntimePinnedFile(string Path, long Size, string Sha256);

/// <summary>
/// The files of the QEMU runtime this launcher starts, each pinned by SHA-256.
/// </summary>
/// <remarks>
/// The installer the runtime is unpacked from is pinned by SHA-512, but once unpacked only
/// the presence and the size of each file used to be checked - against a list written into
/// the same folder at unpack time - and the Store package's own list of hashes was read for
/// file names only. A file changed in place, at its old length, was started.
/// <para>
/// This list is compiled into the launcher (<c>runtime/qemu-runtime-pins.json</c>), so what
/// it trusts is the launcher binary itself and nothing that lies beside the runtime. It names
/// the files <c>scripts/prepare-qemu-payload.ps1</c> keeps from the pinned installer - the
/// executable, every DLL beside it and the firmware and data it reads - which are the same
/// bytes whether the runtime came with the package or was unpacked from the download.
/// </para>
/// <para>
/// What it does not prove: who built those files. That is what a first-party code signature
/// on the runtime would add (<c>requiredSigned</c> in the manifest); the pins only say that
/// the files are the ones this launcher was released with. Nor does it protect against a
/// program that can replace the launcher itself.
/// </para>
/// </remarks>
public sealed class QemuRuntimePins
{
    private const int BufferBytes = 1024 * 1024;

    public QemuRuntimePins(string version, string installerSha512, IReadOnlyList<QemuRuntimePinnedFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        Version = version;
        InstallerSha512 = installerSha512;
        Files = files;
    }

    /// <summary>The pins of the runtime this launcher ships or downloads.</summary>
    public static QemuRuntimePins Default { get; } = ReadEmbedded();

    public string Version { get; }

    /// <summary>The installer these files were unpacked from.</summary>
    public string InstallerSha512 { get; }

    public IReadOnlyList<QemuRuntimePinnedFile> Files { get; }

    public static QemuRuntimePins Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var version = ReadString(root, "version");
            var installer = ReadString(root, "installerSha512");
            if (root.ValueKind != JsonValueKind.Object || string.IsNullOrEmpty(version) || installer is not { Length: 128 }
                || !root.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("The QEMU runtime pins are incomplete.");
            }

            var files = new List<QemuRuntimePinnedFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in filesElement.EnumerateArray())
            {
                var path = ReadString(item, "path");
                var sha256 = ReadString(item, "sha256");
                if (string.IsNullOrWhiteSpace(path) || !IsSafeRelativePath(path)
                    || sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit)
                    || !item.TryGetProperty("size", out var sizeElement) || !sizeElement.TryGetInt64(out var size) || size < 0
                    || !seen.Add(Normalize(path)))
                {
                    throw new InvalidDataException("The QEMU runtime pins contain an invalid entry.");
                }

                files.Add(new QemuRuntimePinnedFile(Normalize(path), size, sha256.ToLowerInvariant()));
            }

            if (files.Count == 0 || !seen.Contains("qemu-system-x86_64.exe"))
            {
                throw new InvalidDataException("The QEMU runtime pins do not name the executable.");
            }

            return new QemuRuntimePins(version, installer.ToLowerInvariant(), files.AsReadOnly());
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The QEMU runtime pins are not valid JSON.", exception);
        }
    }

    /// <summary>
    /// The files the launcher itself writes into a runtime folder, at its top level: the marker
    /// of the installer a download was unpacked from, the list of what was unpacked, and the
    /// payload list a packaged runtime comes with. None of them is read by QEMU.
    /// </summary>
    public static IReadOnlySet<string> BookkeepingFiles { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".dextor-runtime.sha512",
        ".dextor-runtime-files.json",
        "qemu-runtime-files.json"
    };

    /// <summary>
    /// Why the runtime in <paramref name="runtimeDirectory"/> is not the pinned one, or null
    /// when every pinned file is there with its pinned bytes and the folder holds nothing else.
    /// </summary>
    /// <remarks>
    /// Hashing the listed files is not enough. QEMU and the libraries it brings look for more
    /// in their own folder than the list names: Windows loads a DLL from the executable's
    /// folder first, GLib and GStreamer load every module they find in their plug-in folders,
    /// and QEMU reads a configuration file if one is there. So the folder must hold exactly
    /// the pinned files - anywhere below it, hidden or not - apart from the launcher's own
    /// <see cref="BookkeepingFiles"/>; a link or junction inside it is refused as well, since
    /// what it leads to was not checked.
    /// </remarks>
    public string? Verify(string runtimeDirectory, CancellationToken cancellationToken = default)
    {
        try
        {
            var root = System.IO.Path.GetFullPath(runtimeDirectory);
            if (!Directory.Exists(root)) return "The QEMU runtime folder is missing.";
            var buffer = new byte[BufferBytes];
            foreach (var file in Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = System.IO.Path.Combine(root, file.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
                var info = new FileInfo(path);
                if (!info.Exists) return $"The QEMU runtime is incomplete: {file.Path} is missing.";
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return $"The QEMU runtime file {file.Path} is a link, not a file.";
                if (info.Length != file.Size) return $"The QEMU runtime file {file.Path} has an unexpected size.";
                if (!string.Equals(Sha256Of(path, buffer, cancellationToken), file.Sha256, StringComparison.Ordinal))
                {
                    return $"The QEMU runtime file {file.Path} does not match the copy this launcher was released with.";
                }
            }

            foreach (var (relativePath, isLink) in Unpinned(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return isLink
                    ? $"The QEMU runtime folder holds a link: {relativePath}."
                    : $"The QEMU runtime folder holds a file this launcher does not know: {relativePath}.";
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The QEMU runtime could not be checked: {exception.Message}";
        }
    }

    /// <summary>
    /// Deletes everything in <paramref name="runtimeDirectory"/> that <see cref="Verify"/> would
    /// refuse as unknown, and says whether anything was there. For a runtime the launcher
    /// unpacked itself: the installer brings more than the pinned files, and nothing of the
    /// rest is needed.
    /// </summary>
    /// <remarks>A link is removed as a link; what it points at is not touched.</remarks>
    public bool RemoveUnpinned(string runtimeDirectory)
    {
        var root = System.IO.Path.GetFullPath(runtimeDirectory);
        if (!Directory.Exists(root)) return false;
        var removed = false;
        foreach (var (relativePath, _) in Unpinned(root).ToList())
        {
            var path = System.IO.Path.Combine(root, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            // A directory here is always a link (Unpinned does not report ordinary ones);
            // deleting it without recursion removes the link only.
            if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(path, recursive: false);
            else File.Delete(path);
            removed = true;
        }

        return removed;
    }

    /// <summary>
    /// Everything below <paramref name="root"/> that is neither a pinned file nor one of the
    /// launcher's own: unknown files, and links of any kind (which are not walked into).
    /// </summary>
    private IEnumerable<(string RelativePath, bool IsLink)> Unpinned(string root)
    {
        var pinned = Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Hidden and system entries are listed too: a planted file is not found by being hidden.
        var everything = new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false, IgnoreInaccessible = false };
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", everything))
            {
                var relativePath = Normalize(System.IO.Path.GetRelativePath(root, entry.FullName));
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    yield return (relativePath, true);
                }
                else if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry.FullName);
                }
                else if (!pinned.Contains(relativePath)
                    && !(BookkeepingFiles.Contains(relativePath) && !relativePath.Contains('/')))
                {
                    yield return (relativePath, false);
                }
            }
        }
    }

    private static string Sha256Of(string path, byte[] buffer, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static bool IsSafeRelativePath(string path) =>
        !System.IO.Path.IsPathRooted(path)
        && !path.Contains(':', StringComparison.Ordinal)
        && Normalize(path).Split('/').All(segment => segment.Length > 0 && segment != "." && segment != "..");

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static QemuRuntimePins ReadEmbedded()
    {
        using var stream = typeof(QemuRuntimePins).Assembly.GetManifestResourceStream("DexTor.Contracts.qemu-runtime-pins.json")
            ?? throw new InvalidDataException("The embedded QEMU runtime pins are missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }
}
