using DexTor.Contracts;

namespace DexTor.Launcher;

/// <summary>
/// The QEMU manifest for the launcher that is a single file with nothing beside it.
/// </summary>
/// <remarks>
/// <para>
/// A folder build has <c>runtime\qemu-manifest.json</c> next to the executable, and the
/// session host reads it from there. The portable launcher used to get the same file by
/// unpacking everything it carries - all its code included - into <c>%TEMP%\.net</c> at each
/// start, which also meant its elevated copy loaded its code from a folder anyone's program
/// can write to. It no longer unpacks anything, so the manifest it carries inside
/// (<see cref="QemuRuntimeDistribution"/> reads the same one) is written out here instead,
/// into the runtime cache where the QEMU it describes lives.
/// </para>
/// <para>
/// The manifest only lists which files a complete runtime has. It sits in the same folder as
/// those files and is rewritten from the launcher's own copy whenever it differs, so it adds
/// nothing to what that folder already has to be trusted for.
/// </para>
/// </remarks>
internal static class PortableRuntimeManifest
{
    internal const string ManifestFileName = "qemu-manifest.json";
    private const string ResourceName = "DexTor.Contracts.qemu-manifest.json";

    /// <summary>
    /// Whether this launcher is the portable one: a single file with its assemblies inside.
    /// </summary>
    /// <remarks>
    /// An assembly loaded from inside the single file has no location on disk, and that cannot
    /// be changed by putting files beside the executable - unlike a test for a file there.
    /// </remarks>
    internal static bool IsSingleFile
    {
        get
        {
#pragma warning disable IL3000 // Empty in a single-file app: that is the question asked here.
            return string.IsNullOrEmpty(typeof(PortableRuntimeManifest).Assembly.Location);
#pragma warning restore IL3000
        }
    }

    /// <summary>
    /// The folder the session host takes QEMU from when the launcher is the portable file:
    /// always the launcher's own cache, never a folder beside the executable. Null for a folder
    /// build, which keeps the session host's default.
    /// </summary>
    internal static string? RuntimeRoot(string runtimeCacheRoot, bool? singleFile = null) =>
        singleFile ?? IsSingleFile
            ? Path.Combine(runtimeCacheRoot, $"qemu-{QemuRuntimeDistribution.Default.Version}")
            : null;

    /// <summary>
    /// The manifest path to hand to the session host, or null when it should use its own
    /// default: a folder build, or a runtime that brings its own file list.
    /// </summary>
    /// <remarks>
    /// The portable file brings nothing beside itself, so whatever lies in a <c>runtime</c>
    /// folder next to it - in Downloads, say - is not the launcher's and is not looked at.
    /// </remarks>
    internal static string? Resolve(string applicationBaseDirectory, string runtimeCacheRoot, bool? singleFile = null)
    {
        if (singleFile ?? IsSingleFile) return Path.Combine(runtimeCacheRoot, ManifestFileName);
        var runtimeDirectory = Path.Combine(applicationBaseDirectory, "runtime");
        if (File.Exists(Path.Combine(runtimeDirectory, ManifestFileName))
            || File.Exists(Path.Combine(runtimeDirectory, "qemu", "qemu-runtime-files.json"))
            || File.Exists(Path.Combine(runtimeCacheRoot, $"qemu-{QemuRuntimeDistribution.Default.Version}", "qemu-runtime-files.json")))
        {
            return null;
        }

        return Path.Combine(runtimeCacheRoot, ManifestFileName);
    }

    /// <summary>
    /// <see cref="Resolve"/>, with the file written when it is the launcher's to provide.
    /// </summary>
    internal static string? Prepare(string applicationBaseDirectory, string runtimeCacheRoot, bool? singleFile = null)
    {
        var path = Resolve(applicationBaseDirectory, runtimeCacheRoot, singleFile);
        if (path is not null) EnsureWritten(path);
        return path;
    }

    /// <summary>Writes the carried manifest to <paramref name="path"/> unless it is already there, unchanged.</summary>
    internal static void EnsureWritten(string path)
    {
        try
        {
            var content = ReadEmbedded();
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Not ".tmp": the cache cleaner removes those at start.
            var staging = $"{path}.{Guid.NewGuid():N}.new";
            File.WriteAllBytes(staging, content);
            File.Move(staging, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The start then reports that the runtime manifest is missing, which is true.
        }
    }

    internal static byte[] ReadEmbedded()
    {
        using var stream = typeof(QemuRuntimeDistribution).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("The embedded QEMU manifest is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
