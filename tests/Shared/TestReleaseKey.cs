using System.Security.Cryptography;
using DexTor.Release;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace DexTor.TestSupport;

/// <summary>A release statement and its <c>.dxsig</c> file, as the server publishes them next to an image.</summary>
internal sealed record SignedStatement(byte[] Statement, byte[] SignatureFile, ImageStatement Content);

/// <summary>
/// A DXSIG1 release key made for the test run, standing in for the DexTor OS release key whose
/// private half no test has.
/// </summary>
/// <remarks>
/// This is the one way a test gets an image "signed": the launcher's fixture sticks, the
/// download tests and the provisioner tests all sign with a key made here, the way the OS
/// release process does - a canonical release statement, signed with Ed25519 and ML-DSA-65
/// under the image domain. The product never accepts it -
/// <see cref="ImageSigningKey.FromPublicKey"/> is internal to DexTor.Release and visible to the
/// test assemblies only, so the only key production code can name is
/// <see cref="ImageSigningKey.Release"/> (TestKeyIsolationTests holds that in place).
/// </remarks>
internal sealed class TestReleaseKey
{
    public const string DefaultName = "DexTor OS Test";
    public const string DefaultImageName = "DextorOS_1_1_62.iso";
    public const string DefaultVersion = "1.1.62";

    private readonly Ed25519PrivateKeyParameters _ed25519;
    private readonly MLDsaPrivateKeyParameters _mlDsa65;

    public TestReleaseKey(string name = DefaultName)
        : this(name, RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32))
    {
    }

    private TestReleaseKey(string name, byte[] ed25519Seed, byte[] mlDsa65Seed)
    {
        _ed25519 = new Ed25519PrivateKeyParameters(ed25519Seed);
        _mlDsa65 = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, mlDsa65Seed);
        PublicKey = [.. _ed25519.GeneratePublicKey().GetEncoded(), .. _mlDsa65.GetPublicKeyEncoded()];
        Public = ImageSigningKey.FromPublicKey(name, "test", PublicKey);
    }

    /// <summary>The key of a test vector: <c>secret_key_hex</c> = ed25519_seed(32) || mldsa65_seed(32).</summary>
    public static TestReleaseKey FromSeeds(byte[] secretKey) =>
        new(DefaultName, secretKey[..32], secretKey[32..64]);

    /// <summary>One key for the whole test run, for tests that do not need a second one.</summary>
    public static TestReleaseKey Shared { get; } = new();

    /// <summary>ed25519_pk(32) || mldsa65_pk(1952).</summary>
    public byte[] PublicKey { get; }

    public ImageSigningKey Public { get; }

    /// <summary>The 3373 signature bytes of <paramref name="message"/> under <paramref name="domain"/>.</summary>
    public byte[] SignBytes(byte[] message, string domain = ImageSigningKey.Domain)
    {
        var signed = Dxsig1.SignedBytes(PublicKey, domain, message);
        var ed = new Ed25519Signer();
        ed.Init(true, _ed25519);
        ed.BlockUpdate(signed, 0, signed.Length);
        var pq = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
        pq.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithRandom(_mlDsa65, new SecureRandom()));
        pq.BlockUpdate(signed, 0, signed.Length);
        return [.. ed.GenerateSignature(), .. pq.GenerateSignature()];
    }

    /// <summary>The <c>.dxsig</c> file for exactly these bytes, whatever they are.</summary>
    public byte[] SignStatementBytes(byte[] statement) => ImageSigningKey.EncodeSignatureFile(SignBytes(statement));

    /// <summary>The release statement of <paramref name="image"/> and its signature, as published.</summary>
    public SignedStatement SignImage(byte[] image, string name = DefaultImageName, string version = DefaultVersion)
    {
        var content = StatementFor(image, name, version);
        var statement = content.ToCanonicalBytes();
        return new SignedStatement(statement, SignStatementBytes(statement), content);
    }

    public SignedStatement SignFile(string path, string name = DefaultImageName, string version = DefaultVersion) =>
        SignImage(File.ReadAllBytes(path), name, version);

    /// <summary>What the release process states about <paramref name="image"/>.</summary>
    public static ImageStatement StatementFor(byte[] image, string name = DefaultImageName, string version = DefaultVersion) =>
        new(name, version, Convert.ToHexStringLower(SHA256.HashData(image)), Convert.ToHexStringLower(SHA512.HashData(image)), image.LongLength);
}
