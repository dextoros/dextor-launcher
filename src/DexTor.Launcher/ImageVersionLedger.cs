using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using DexTor.Contracts;

namespace DexTor.Launcher;

/// <summary>What the ledger says about an image the release index offers.</summary>
/// <param name="Accepted">False: the image is older than one this installation has verified.</param>
/// <param name="Offered">The version the offer is taken to be, when one could be told.</param>
/// <param name="Highest">The highest version verified here so far, when there is one.</param>
public sealed record ImageVersionVerdict(bool Accepted, ImageVersion? Offered, ImageVersion? Highest);

/// <summary>
/// Remembers which DexTor OS images this installation has verified, so that the release index
/// cannot quietly send it back to an older one.
/// </summary>
/// <remarks>
/// <para>
/// The release signature proves an image was made by the release key; it does not say the image
/// is the current one. Every old release stays validly signed for ever, and lastversion.link,
/// which names the current one, is not signed at all. So the launcher keeps its own memory: the
/// highest version it has verified, and the SHA-256 of the images it verified with the version
/// each was first seen under. An offer below the highest version is refused, and so is an image
/// already known as an older version that comes back under a newer name.
/// </para>
/// <para>
/// What this does not do: the version is read from the file name, which nothing signs. Someone
/// who controls the server can publish an old image this installation has never seen under a
/// higher version number, and it is accepted. Closing that needs a version inside signed data -
/// a signed release manifest from the server.
/// </para>
/// <para>
/// The file is plain JSON under %LOCALAPPDATA%\DexTor, next to the caches but outside the cache
/// folders the launcher cleans. It is not protected against the person's own account: a program
/// running as them could delete it just as it could replace the launcher. A missing or unreadable
/// file means "nothing verified yet", exactly as on a fresh installation.
/// </para>
/// </remarks>
public sealed class ImageVersionLedger
{
    /// <summary>The file's name under <see cref="DexTorStorage.Root"/>.</summary>
    public const string LedgerFileName = "image-versions.json";

    /// <summary>How many verified images are remembered by SHA-256; the oldest are dropped.</summary>
    internal const int MaxImages = 32;

    /// <summary>A ledger of this size is not one this launcher wrote.</summary>
    private const long MaxFileBytes = 64 * 1024;

    private const int Schema = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly object _gate = new();

    public ImageVersionLedger(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    /// <summary>The ledger of the person running the launcher.</summary>
    public static ImageVersionLedger ForCurrentUser() => new(Path.Combine(DexTorStorage.Root, LedgerFileName));

    /// <summary>
    /// Whether an image named <paramref name="fileName"/> whose signed SHA-256 is
    /// <paramref name="sha256"/> may be used, given what was verified here before.
    /// </summary>
    public ImageVersionVerdict Check(string fileName, string sha256)
    {
        State state;
        lock (_gate)
        {
            state = Read();
        }

        var named = ImageVersion.TryParseFromFileName(fileName);
        var highest = state.Highest;
        if (highest is null)
        {
            return new ImageVersionVerdict(true, named, null);
        }

        // An image verified before keeps the version it was first seen under, whatever it is
        // called now: an old image renamed to look new is still the old image.
        var known = state.Images.FirstOrDefault(image => string.Equals(image.Sha256, sha256, StringComparison.OrdinalIgnoreCase));
        if (known is not null)
        {
            return new ImageVersionVerdict(known.Version >= highest, known.Version, highest);
        }

        // A new image must say which version it is, and that must not be below what is known.
        return new ImageVersionVerdict(named is not null && named >= highest, named, highest);
    }

    /// <summary>
    /// Remembers that the image named <paramref name="fileName"/> with <paramref name="sha256"/>
    /// was verified: its signed statement held and the file matched what it states.
    /// </summary>
    /// <remarks>A name without a version records nothing. Failing to write is not an error for the caller.</remarks>
    public void Record(string fileName, string sha256)
    {
        var version = ImageVersion.TryParseFromFileName(fileName);
        if (version is null || string.IsNullOrWhiteSpace(sha256))
        {
            return;
        }

        lock (_gate)
        {
            var state = Read();
            if (state.Images.Any(image => string.Equals(image.Sha256, sha256, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            state.Images.Add(new KnownImage(version, sha256.ToLowerInvariant()));
            if (state.Images.Count > MaxImages)
            {
                state.Images.RemoveRange(0, state.Images.Count - MaxImages);
            }

            var highest = state.Highest is null || version > state.Highest ? version : state.Highest;
            Write(new State(highest, state.Images));
        }
    }

    /// <summary>
    /// The version an image with this SHA-256 was verified under on this computer; null when it
    /// was never verified here. Used to name the image on a stick that records no version.
    /// </summary>
    public ImageVersion? FindVersion(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return null;
        }

        lock (_gate)
        {
            return Read().Images
                .FirstOrDefault(image => string.Equals(image.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
                ?.Version;
        }
    }

    private sealed record KnownImage(ImageVersion Version, string Sha256);

    private sealed record State(ImageVersion? Highest, List<KnownImage> Images)
    {
        internal static State Empty => new(null, []);
    }

    private sealed class FileModel
    {
        public int Schema { get; set; }

        public string? Highest { get; set; }

        public List<FileImage>? Images { get; set; }
    }

    private sealed class FileImage
    {
        public string? Version { get; set; }

        public string? Sha256 { get; set; }
    }

    private State Read()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return State.Empty;
            }

            var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_path), JsonOptions);
            if (model is null || model.Schema != Schema)
            {
                return State.Empty;
            }

            var images = new List<KnownImage>();
            foreach (var image in model.Images ?? [])
            {
                if (ImageVersion.TryParse(image.Version) is { } version
                    && image.Sha256 is { Length: 64 } sha256
                    && sha256.All(Uri.IsHexDigit))
                {
                    images.Add(new KnownImage(version, sha256.ToLowerInvariant()));
                }
            }

            // The highest version never falls below a remembered image, even if the two
            // fields of the file disagree.
            var highest = ImageVersion.TryParse(model.Highest);
            foreach (var image in images)
            {
                if (highest is null || image.Version > highest)
                {
                    highest = image.Version;
                }
            }

            return new State(highest, images);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return State.Empty;
        }
    }

    private void Write(State state)
    {
        string? temporary = null;
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var model = new FileModel
            {
                Schema = Schema,
                Highest = state.Highest?.ToString(),
                Images = state.Images
                    .Select(image => new FileImage { Version = image.Version.ToString(), Sha256 = image.Sha256 })
                    .ToList()
            };
            temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(model, JsonOptions));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The image is still verified; only the memory of it is lost.
            try
            {
                if (temporary is not null) File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
