using System.Globalization;

namespace DexTor.Contracts;

/// <summary>The version of a DexTor OS image as its file name states it: <c>DextorOS_1_1_49.iso</c> is 1.1.49.</summary>
/// <remarks>
/// The version is read from the file name because nothing else carries it yet: the release
/// signature covers the image's SHA-256 and not its name or number. So this value orders
/// images, but it is not authenticated - whoever publishes a file chooses its name.
/// </remarks>
public sealed class ImageVersion : IComparable<ImageVersion>, IEquatable<ImageVersion>
{
    /// <summary>Two to four numbers: 1.1, 1.1.49, 1.1.49.2.</summary>
    public const int MinParts = 2;
    public const int MaxParts = 4;

    /// <summary>No part is longer than this, so a part always fits an int.</summary>
    private const int MaxPartDigits = 6;

    private readonly int[] _parts;

    private ImageVersion(int[] parts) => _parts = parts;

    /// <summary>Reads "1.1.49" (also "1_1_49"); null when the text is not such a version.</summary>
    public static ImageVersion? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var pieces = text.Split('.', '_');
        if (pieces.Length is < MinParts or > MaxParts)
        {
            return null;
        }

        var parts = new int[pieces.Length];
        for (var index = 0; index < pieces.Length; index++)
        {
            var piece = pieces[index];
            if (piece.Length is 0 or > MaxPartDigits || !piece.All(char.IsAsciiDigit))
            {
                return null;
            }

            parts[index] = int.Parse(piece, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        return new ImageVersion(parts);
    }

    /// <summary>
    /// The version an image file name ends with: <c>DextorOS_1_1_49.iso</c> gives 1.1.49. Null
    /// when the name does not end with one.
    /// </summary>
    public static ImageVersion? TryParseFromFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)
            || !fileName.EndsWith(ImageFileName.Extension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stem = fileName[..^ImageFileName.Extension.Length];
        var start = stem.Length;
        while (start > 0 && (char.IsAsciiDigit(stem[start - 1]) || stem[start - 1] is '.' or '_'))
        {
            start--;
        }

        // "DextorOS_1_1_49": the run of digits and separators starts with the separator
        // that ends the product name.
        return TryParse(stem[start..].TrimStart('.', '_'));
    }

    public int CompareTo(ImageVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        // 1.1 and 1.1.0 are the same version.
        for (var index = 0; index < Math.Max(_parts.Length, other._parts.Length); index++)
        {
            var mine = index < _parts.Length ? _parts[index] : 0;
            var theirs = index < other._parts.Length ? other._parts[index] : 0;
            if (mine != theirs)
            {
                return mine.CompareTo(theirs);
            }
        }

        return 0;
    }

    public bool Equals(ImageVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => Equals(obj as ImageVersion);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        var significant = _parts.Length;
        while (significant > 0 && _parts[significant - 1] == 0)
        {
            significant--;
        }

        for (var index = 0; index < significant; index++)
        {
            hash.Add(_parts[index]);
        }

        return hash.ToHashCode();
    }

    public override string ToString() => string.Join('.', _parts);

    public static bool operator ==(ImageVersion? left, ImageVersion? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(ImageVersion? left, ImageVersion? right) => !(left == right);

    public static bool operator <(ImageVersion left, ImageVersion right) => left.CompareTo(right) < 0;

    public static bool operator >(ImageVersion left, ImageVersion right) => left.CompareTo(right) > 0;

    public static bool operator <=(ImageVersion left, ImageVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >=(ImageVersion left, ImageVersion right) => left.CompareTo(right) >= 0;
}
