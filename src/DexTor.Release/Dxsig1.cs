using System.Security.Cryptography;
using System.Text;

using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace DexTor.Release;

/// <summary>Why a DXSIG1 signature was not accepted; the classes of the shared test vectors.</summary>
public enum Dxsig1Outcome
{
    Valid,

    /// <summary>The key is not 1984 bytes or the signature not 3373.</summary>
    InvalidLength,

    /// <summary>The Ed25519 half of the key is a small-order point.</summary>
    InvalidKey,

    /// <summary>The domain is not 1 to 64 bytes in 0x21..0x7e.</summary>
    InvalidDomain,

    /// <summary>One half or both do not verify, or R is a small-order point.</summary>
    BadSignature
}

/// <summary>
/// DXSIG1: an Ed25519 signature and an ML-DSA-65 signature over the same bytes, both required.
/// </summary>
/// <remarks>
/// <code>
/// PK = ed25519_pk(32) || mldsa65_pk(1952)                       1984 bytes
/// S  = ed25519_sig(64) || mldsa65_sig(3309)                     3373 bytes
/// M' = "DXSIG1" || 0x00 || SHA-256(PK) || u8(len(domain)) || domain || message
/// </code>
/// The hash of the whole key in M' ties the two halves to one key: an Ed25519 half of one key
/// with the ML-DSA half of another signs different bytes. Ed25519 is RFC 8032 with a canonical
/// S; ML-DSA-65 is FIPS 204, pure, with an empty context. The small-order Ed25519 encodings are
/// refused here, before the library is called, for the key and for R: common verifiers accept
/// signatures made with them, and which ones BouncyCastle accepts is not relied on. Both
/// halves are checked with BouncyCastle, so the answer does not depend on the Windows build.
/// </remarks>
public sealed class Dxsig1
{
    public const int Ed25519PublicKeyLength = 32;
    public const int MlDsa65PublicKeyLength = 1952;
    public const int PublicKeyLength = Ed25519PublicKeyLength + MlDsa65PublicKeyLength;
    public const int Ed25519SignatureLength = 64;
    public const int MlDsa65SignatureLength = 3309;
    public const int SignatureLength = Ed25519SignatureLength + MlDsa65SignatureLength;
    public const int MaxDomainLength = 64;

    private static readonly byte[] Magic = "DXSIG1\0"u8.ToArray();

    /// <summary>
    /// The Ed25519 encodings of points of small order, with the sign bit (the top bit of the
    /// last byte) cleared: the eight-torsion points of edwards25519 (the same table as libsodium's blocklist).
    /// </summary>
    private static readonly byte[][] SmallOrderEncodings =
    [
        Convert.FromHexString("0000000000000000000000000000000000000000000000000000000000000000"),
        Convert.FromHexString("0100000000000000000000000000000000000000000000000000000000000000"),
        Convert.FromHexString("ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f"),
        Convert.FromHexString("edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f"),
        Convert.FromHexString("eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f"),
        Convert.FromHexString("26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc05"),
        Convert.FromHexString("c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a"),
    ];

    /// <summary>Checks one half: public key, signed bytes, signature.</summary>
    internal delegate bool HalfVerifier(byte[] publicKey, byte[] message, byte[] signature);

    private readonly HalfVerifier _ed25519;
    private readonly HalfVerifier _mlDsa65;

    /// <summary>The verifier the product uses: both halves checked by BouncyCastle.</summary>
    public static Dxsig1 Default { get; } = new(VerifyEd25519, VerifyMlDsa65);

    /// <summary>
    /// A verifier with other half checks. Internal: the tests stand the library in with
    /// "always valid" to show the checks before it refuse on their own.
    /// </summary>
    internal Dxsig1(HalfVerifier ed25519, HalfVerifier mlDsa65)
    {
        _ed25519 = ed25519;
        _mlDsa65 = mlDsa65;
    }

    /// <summary>Whether <paramref name="signature"/> is a DXSIG1 signature of <paramref name="message"/> under <paramref name="domain"/>.</summary>
    public Dxsig1Outcome Verify(ReadOnlySpan<byte> publicKey, string domain, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeyLength || signature.Length != SignatureLength)
        {
            return Dxsig1Outcome.InvalidLength;
        }

        if (!IsValidDomain(domain))
        {
            return Dxsig1Outcome.InvalidDomain;
        }

        var edKey = publicKey[..Ed25519PublicKeyLength];
        if (IsSmallOrder(edKey))
        {
            return Dxsig1Outcome.InvalidKey;
        }

        var edSignature = signature[..Ed25519SignatureLength];
        if (IsSmallOrder(edSignature[..32]))
        {
            return Dxsig1Outcome.BadSignature;
        }

        var signed = SignedBytes(publicKey, domain, message);
        // Both halves are always checked: neither result decides alone.
        var edValid = _ed25519(edKey.ToArray(), signed, edSignature.ToArray());
        var pqValid = _mlDsa65(publicKey[Ed25519PublicKeyLength..].ToArray(), signed, signature[Ed25519SignatureLength..].ToArray());
        return edValid & pqValid ? Dxsig1Outcome.Valid : Dxsig1Outcome.BadSignature;
    }

    /// <summary>M': what both halves sign.</summary>
    public static byte[] SignedBytes(ReadOnlySpan<byte> publicKey, string domain, ReadOnlySpan<byte> message)
    {
        if (!IsValidDomain(domain)) throw new ArgumentException("The DXSIG1 domain is 1 to 64 bytes in 0x21..0x7e.", nameof(domain));
        var domainBytes = Encoding.ASCII.GetBytes(domain);
        var result = new byte[Magic.Length + SHA256.HashSizeInBytes + 1 + domainBytes.Length + message.Length];
        var at = 0;
        Magic.CopyTo(result, at);
        at += Magic.Length;
        SHA256.HashData(publicKey, result.AsSpan(at, SHA256.HashSizeInBytes));
        at += SHA256.HashSizeInBytes;
        result[at++] = (byte)domainBytes.Length;
        domainBytes.CopyTo(result, at);
        at += domainBytes.Length;
        message.CopyTo(result.AsSpan(at));
        return result;
    }

    /// <summary>1 to 64 bytes, each a printable ASCII character other than space.</summary>
    public static bool IsValidDomain(string? domain) =>
        domain is { Length: > 0 and <= MaxDomainLength } && domain.All(c => c is >= '\x21' and <= '\x7e');

    /// <summary>One of the seven small-order encodings, compared with the sign bit cleared.</summary>
    internal static bool IsSmallOrder(ReadOnlySpan<byte> encoding)
    {
        if (encoding.Length != 32) return false;
        Span<byte> masked = stackalloc byte[32];
        encoding.CopyTo(masked);
        masked[31] &= 0x7f;
        var found = false;
        foreach (var candidate in SmallOrderEncodings)
        {
            // No early exit: the answer takes as long whichever encoding it is.
            found |= CryptographicOperations.FixedTimeEquals(masked, candidate);
        }

        return found;
    }

    private static bool VerifyEd25519(byte[] publicKey, byte[] message, byte[] signature)
    {
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey));
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool VerifyMlDsa65(byte[] publicKey, byte[] message, byte[] signature)
    {
        try
        {
            var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
            verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, publicKey));
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
