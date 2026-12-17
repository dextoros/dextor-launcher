using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DexTor.Release;

/// <summary>
/// The release statement of a DexTor OS image: what the release key signs instead of the image.
/// </summary>
/// <remarks>
/// The exact bytes are signed, and they are the canonical JSON of their own content - one
/// object, keys sorted, separators <c>,</c> and <c>:</c>, no whitespace, UTF-8, no trailing
/// newline, exactly six keys:
/// <code>{"format":"dextor-os-image-statement-v1","name":"DextorOS_1_1_30.iso","sha256":"…","sha512":"…","size":1995177984,"version":"1.1.30"}</code>
/// A statement with another key, a missing one, another format, or bytes that are not the
/// canonical form of what they say is refused, so one content has one signed form. The image
/// is accepted only when its size, SHA-256 and SHA-512 are all the statement's.
/// </remarks>
public sealed record ImageStatement(string Name, string Version, string Sha256, string Sha512, long Size)
{
    public const string FormatName = "dextor-os-image-statement-v1";

    /// <summary>Far above any real statement (about 330 bytes); a larger file is not one.</summary>
    public const int MaxBytes = 1024;

    private const int MaxTextLength = 128;

    private static readonly string[] Keys = ["format", "name", "sha256", "sha512", "size", "version"];

    /// <summary>The statement these bytes are, or null when they are not exactly a canonical one.</summary>
    public static ImageStatement? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaxBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 2
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != Keys.Length
                || !properties.Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(Keys))
            {
                return null;
            }

            if (Text(root, "format") != FormatName
                || Text(root, "name") is not { } name || !IsPlainText(name)
                || Text(root, "version") is not { } version || !IsPlainText(version)
                || Text(root, "sha256") is not { } sha256 || !IsLowerHex(sha256, 64)
                || Text(root, "sha512") is not { } sha512 || !IsLowerHex(sha512, 128)
                || root.GetProperty("size") is not { ValueKind: JsonValueKind.Number } sizeElement
                || !sizeElement.TryGetInt64(out var size) || size <= 0)
            {
                return null;
            }

            var statement = new ImageStatement(name, version, sha256, sha512, size);
            // Re-serialised and compared byte for byte: spacing, key order, escapes, a size
            // written as 1.0e3 or with a leading zero all make other bytes, and are refused.
            return bytes.SequenceEqual(statement.ToCanonicalBytes()) ? statement : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The one byte form this statement is signed in.</summary>
    public byte[] ToCanonicalBytes() => Encoding.UTF8.GetBytes(
        "{\"format\":\"" + FormatName
        + "\",\"name\":\"" + Name
        + "\",\"sha256\":\"" + Sha256
        + "\",\"sha512\":\"" + Sha512
        + "\",\"size\":" + Size.ToString(CultureInfo.InvariantCulture)
        + ",\"version\":\"" + Version
        + "\"}");

    /// <summary>Whether an image of this size and these digests is the one the statement names.</summary>
    public bool Describes(long size, ReadOnlySpan<byte> sha256, ReadOnlySpan<byte> sha512) =>
        size == Size
        && sha256.Length == SHA256.HashSizeInBytes
        && sha512.Length == SHA512.HashSizeInBytes
        && string.Equals(Convert.ToHexStringLower(sha256), Sha256, StringComparison.Ordinal)
        && string.Equals(Convert.ToHexStringLower(sha512), Sha512, StringComparison.Ordinal);

    private static string? Text(JsonElement root, string key) =>
        root.GetProperty(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>
    /// A name or version: letters, digits, '.', '_', '-' and '+'. Nothing that JSON would
    /// escape, so the canonical form is the text itself.
    /// </summary>
    private static bool IsPlainText(string text) =>
        text.Length is > 0 and <= MaxTextLength
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+');

    private static bool IsLowerHex(string text, int length) =>
        text.Length == length && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}
