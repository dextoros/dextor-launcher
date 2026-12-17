using System.Security.Cryptography;
using System.Text;

namespace DexTor.Release;

/// <summary>
/// The key DexTor OS images are signed with, and the check of an image's release statement.
/// </summary>
/// <remarks>
/// Next to the image the server publishes <c>&lt;image&gt;.statement.json</c>, the release
/// statement (<see cref="ImageStatement"/>: name, version, size, SHA-256 and SHA-512 of the
/// image), and <c>&lt;image&gt;.statement.json.dxsig</c>, the release key's DXSIG1 signature of
/// those exact bytes (<see cref="Dxsig1"/>: Ed25519 and ML-DSA-65, both required) under the
/// domain <c>dextor/os-image/v1</c>. Only the public half is in the launcher. An image is used
/// only when the signature holds and the size and both digests the launcher computed itself are
/// the statement's. Nothing else the server says about the image is trusted. The earlier
/// <c>.sig</c> file is not read in any form.
/// </remarks>
public sealed class ImageSigningKey
{
    /// <summary>The DXSIG1 domain of an image statement.</summary>
    public const string Domain = "dextor/os-image/v1";

    /// <summary>Appended to the image's name: <c>DextorOS_1_1_62.iso.statement.json</c>.</summary>
    public const string StatementSuffix = ".statement.json";

    /// <summary>Appended to the image's name: <c>DextorOS_1_1_62.iso.statement.json.dxsig</c>.</summary>
    public const string SignatureSuffix = StatementSuffix + ".dxsig";

    /// <summary>The <c>.dxsig</c> file: base64 of 3373 bytes, 4500 characters, and one line feed.</summary>
    public const int SignatureFileBytes = (Dxsig1.SignatureLength + 2) / 3 * 4 + 1;

    /// <summary>The DexTor OS release key; its private half stays with the holder of the DexTor OS release key.</summary>
    public static ImageSigningKey Release { get; } = FromPublicKey("DexTor OS Release", "os-image-2026-12", Convert.FromBase64String(
        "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"));

    private readonly byte[] _publicKey;
    private readonly Dxsig1 _verifier;

    private ImageSigningKey(string name, string keyId, byte[] publicKey, Dxsig1 verifier)
    {
        Name = name;
        KeyId = keyId;
        _publicKey = publicKey;
        _verifier = verifier;
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(publicKey));
        var shortHex = Fingerprint[..40].ToUpperInvariant();
        ShortFingerprint = string.Join(' ', Enumerable.Range(0, shortHex.Length / 4).Select(i => shortHex.Substring(i * 4, 4)));
    }

    /// <summary>What the key is called on screen, "DexTor OS Release".</summary>
    public string Name { get; }

    /// <summary>The key's id in the release process, "os-image-2026-12".</summary>
    public string KeyId { get; }

    /// <summary>SHA-256 of the 1984 public key bytes, lower-case hex: the name the key is published under.</summary>
    public string Fingerprint { get; }

    /// <summary>The first 20 bytes of <see cref="Fingerprint"/> in groups of four, "2A91 41FA ...", for step 3.</summary>
    public string ShortFingerprint { get; }

    /// <summary>The key's 1984 bytes, a copy.</summary>
    public byte[] PublicKey => (byte[])_publicKey.Clone();

    /// <summary>
    /// A key other than the release key. Internal: only this assembly and the test assemblies
    /// can make one, so no code of the product can be handed a key that is not
    /// <see cref="Release"/>.
    /// </summary>
    internal static ImageSigningKey FromPublicKey(string name, string keyId, byte[] publicKey, Dxsig1? verifier = null)
    {
        if (publicKey is not { Length: Dxsig1.PublicKeyLength })
        {
            throw new ArgumentException("An image signing key is the 1984 bytes of a DXSIG1 public key.", nameof(publicKey));
        }

        return new ImageSigningKey(name, keyId, (byte[])publicKey.Clone(), verifier ?? Dxsig1.Default);
    }

    /// <summary>
    /// The statement in <paramref name="statement"/> when <paramref name="signatureFile"/> - the
    /// <c>.dxsig</c> file as published - is this key's DXSIG1 signature of exactly those bytes,
    /// and they are a canonical statement; otherwise null.
    /// </summary>
    public ImageStatement? VerifyStatement(ReadOnlySpan<byte> statement, ReadOnlySpan<byte> signatureFile)
    {
        if (DecodeSignatureFile(signatureFile) is not { } signature) return null;
        if (_verifier.Verify(_publicKey, Domain, statement, signature) != Dxsig1Outcome.Valid) return null;
        return ImageStatement.Parse(statement);
    }

    /// <summary>
    /// The 3373 signature bytes of a <c>.dxsig</c> file: standard padded base64 followed by one
    /// line feed and nothing else. Any other form is not one.
    /// </summary>
    public static byte[]? DecodeSignatureFile(ReadOnlySpan<byte> file)
    {
        if (file.Length != SignatureFileBytes || file[^1] != (byte)'\n') return null;
        var text = Encoding.ASCII.GetString(file[..^1]);
        if (!text.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return null;
        try
        {
            var bytes = Convert.FromBase64String(text);
            // Re-encoded and compared, so the one signature has one file.
            return bytes.Length == Dxsig1.SignatureLength && Convert.ToBase64String(bytes) == text ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The <c>.dxsig</c> file for these signature bytes, as the release process writes it.</summary>
    public static byte[] EncodeSignatureFile(ReadOnlySpan<byte> signature) =>
        Encoding.ASCII.GetBytes(Convert.ToBase64String(signature) + "\n");
}
