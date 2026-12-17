using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DexTor.Release;
using FluentAssertions;
using Org.BouncyCastle.Crypto.Parameters;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// DXSIG1 against its known-answer vectors (<c>tests/Shared/Vectors/dxsig1.json</c>,
/// format <c>dxsig1-kat-v2</c>): every valid one accepted, every invalid one refused, by name.
/// </summary>
public sealed class Dxsig1Tests
{
    private static readonly Lazy<JsonElement> Vectors = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Vectors", "dxsig1.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone();
    });

    private static JsonElement Vector(string list, string name) =>
        Vectors.Value.GetProperty(list).EnumerateArray().Single(vector => vector.GetProperty("name").GetString() == name);

    private static string Text(JsonElement vector, string key) => vector.GetProperty(key).GetString()!;

    private static Dxsig1Outcome VerifyVector(JsonElement vector, Dxsig1? verifier = null) =>
        (verifier ?? Dxsig1.Default).Verify(
            Convert.FromBase64String(Text(vector, "public_key_b64")),
            Text(vector, "domain"),
            Convert.FromHexString(Text(vector, "msg_hex")),
            Convert.FromBase64String(Text(vector, "signature_b64")));

    public static TheoryData<string> ValidNames() =>
        [.. Vectors.Value.GetProperty("valid").EnumerateArray().Select(vector => Text(vector, "name"))];

    public static TheoryData<string> InvalidNames() =>
        [.. Vectors.Value.GetProperty("invalid").EnumerateArray().Select(vector => Text(vector, "name"))];

    [Fact]
    public void TheVectorsAreTheSecondFormatWithFiveValidAndTwentyTwoInvalid()
    {
        // dxsig1-kat-v1 files sign other bytes and must not be used.
        Text(Vectors.Value, "format").Should().Be("dxsig1-kat-v2");
        Vectors.Value.GetProperty("valid").GetArrayLength().Should().Be(5);
        Vectors.Value.GetProperty("invalid").GetArrayLength().Should().Be(22);
    }

    [Theory]
    [MemberData(nameof(ValidNames))]
    public void EveryValidVectorIsAccepted(string name)
    {
        VerifyVector(Vector("valid", name)).Should().Be(Dxsig1Outcome.Valid);
    }

    [Theory]
    [MemberData(nameof(ValidNames))]
    public void TheKeySignedBytesAndEd25519HalfAreReproducedFromTheSeeds(string name)
    {
        var vector = Vector("valid", name);
        var key = TestSupport.TestReleaseKey.FromSeeds(Convert.FromHexString(Text(vector, "secret_key_hex")));
        var message = Convert.FromHexString(Text(vector, "msg_hex"));

        Convert.ToBase64String(key.PublicKey).Should().Be(Text(vector, "public_key_b64"));
        Convert.ToHexStringLower(SHA256.HashData(key.PublicKey)).Should().Be(Text(vector, "fingerprint"));
        Convert.ToHexStringLower(Dxsig1.SignedBytes(key.PublicKey, Text(vector, "domain"), message))
            .Should().Be(Text(vector, "signed_bytes_hex"));
        // ML-DSA signing is randomised; Ed25519 is not, so its half must be the vector's.
        var mine = key.SignBytes(message, Text(vector, "domain"));
        mine[..64].Should().Equal(Convert.FromBase64String(Text(vector, "signature_b64"))[..64]);
        Dxsig1.Default.Verify(key.PublicKey, Text(vector, "domain"), message, mine).Should().Be(Dxsig1Outcome.Valid);
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void EveryInvalidVectorIsRefusedForItsOwnReason(string name)
    {
        var vector = Vector("invalid", name);
        var expected = Text(vector, "error") switch
        {
            "bad-signature" => Dxsig1Outcome.BadSignature,
            "invalid-length" => Dxsig1Outcome.InvalidLength,
            "invalid-key" => Dxsig1Outcome.InvalidKey,
            "invalid-domain" => Dxsig1Outcome.InvalidDomain,
            var other => throw new InvalidOperationException($"Unknown error class {other}.")
        };

        VerifyVector(vector).Should().Be(expected, Text(vector, "why"));
    }

    [Theory]
    [InlineData("ed25519-small-order-public-key", Dxsig1Outcome.InvalidKey)]
    [InlineData("ed25519-small-order-r", Dxsig1Outcome.BadSignature)]
    public void SmallOrderPointsAreRefusedBeforeTheLibraryIsAsked(string name, Dxsig1Outcome expected)
    {
        var vector = Vector("invalid", name);
        vector.GetProperty("unguarded_ed25519_accepts").GetBoolean().Should().BeTrue();
        var asked = 0;
        // Both library calls stood in with "valid": only the DXSIG1 rule is left to refuse.
        var credulous = new Dxsig1((_, _, _) => { asked++; return true; }, (_, _, _) => { asked++; return true; });

        VerifyVector(vector, credulous).Should().Be(expected);
        asked.Should().Be(0);
    }

    [Fact]
    public void AllSevenSmallOrderEncodingsAreRefusedWithAndWithoutTheSignBit()
    {
        string[] encodings =
        [
            "0000000000000000000000000000000000000000000000000000000000000000",
            "0100000000000000000000000000000000000000000000000000000000000000",
            "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
            "edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
            "eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
            "26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc05",
            "c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a",
        ];
        var credulous = new Dxsig1((_, _, _) => true, (_, _, _) => true);
        var key = TestSupport.TestReleaseKey.Shared;
        foreach (var hex in encodings)
        {
            foreach (var signBit in new byte[] { 0x00, 0x80 })
            {
                var point = Convert.FromHexString(hex);
                point[31] |= signBit;
                Dxsig1.IsSmallOrder(point).Should().BeTrue(hex);

                byte[] publicKey = [.. point, .. key.PublicKey[32..]];
                credulous.Verify(publicKey, "d", [1], new byte[Dxsig1.SignatureLength]).Should().Be(Dxsig1Outcome.InvalidKey);

                var signature = key.SignBytes([1], "d");
                point.CopyTo(signature, 0);
                credulous.Verify(key.PublicKey, "d", [1], signature).Should().Be(Dxsig1Outcome.BadSignature);
            }
        }

        Dxsig1.IsSmallOrder(key.PublicKey.AsSpan(..32)).Should().BeFalse();
    }

    [Fact]
    public void BothHalvesAreAlwaysAskedAndBothMustHold()
    {
        var key = TestSupport.TestReleaseKey.Shared;
        var signature = key.SignBytes([7], "d");
        var asked = new List<string>();
        var edOnly = new Dxsig1((_, _, _) => { asked.Add("ed"); return true; }, (_, _, _) => { asked.Add("pq"); return false; });
        var pqOnly = new Dxsig1((_, _, _) => { asked.Add("ed"); return false; }, (_, _, _) => { asked.Add("pq"); return true; });

        edOnly.Verify(key.PublicKey, "d", [7], signature).Should().Be(Dxsig1Outcome.BadSignature);
        pqOnly.Verify(key.PublicKey, "d", [7], signature).Should().Be(Dxsig1Outcome.BadSignature);
        asked.Should().Equal("ed", "pq", "ed", "pq");
    }

    // ------------------------------------------------------------------ the embedded key

    [Fact]
    public void TheEmbeddedKeyIsTheOsImageKeyOfDecember2026()
    {
        var key = ImageSigningKey.Release;

        key.PublicKey.Should().HaveCount(1984);
        key.KeyId.Should().Be("os-image-2026-12");
        key.Fingerprint.Should().Be("2a9141fad749f41ff5430a24192b42352694b598d7f0b30c7463ee319748fe0e");
        key.ShortFingerprint.Should().Be("2A91 41FA D749 F41F F543 0A24 192B 4235 2694 B598");
        Dxsig1.IsSmallOrder(key.PublicKey.AsSpan(..32)).Should().BeFalse();
        // The ML-DSA half parses as an ML-DSA-65 key.
        MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, key.PublicKey[32..]).GetEncoded()
            .Should().Equal(key.PublicKey[32..]);
    }

    // ------------------------------------------------------------------ the statement

    private static readonly byte[] Image = Encoding.ASCII.GetBytes("a DexTor OS image, as far as these tests go");

    [Fact]
    public void ASignedCanonicalStatementIsAccepted()
    {
        var key = TestSupport.TestReleaseKey.Shared;
        var signed = key.SignImage(Image);

        var statement = key.Public.VerifyStatement(signed.Statement, signed.SignatureFile);

        statement.Should().Be(signed.Content);
        statement!.Describes(Image.LongLength, SHA256.HashData(Image), SHA512.HashData(Image)).Should().BeTrue();
        Encoding.UTF8.GetString(signed.Statement).Should().StartWith("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"");
    }

    [Fact]
    public void AnEditedStatementIsRefused()
    {
        var key = TestSupport.TestReleaseKey.Shared;
        var signed = key.SignImage(Image);
        var edited = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(signed.Statement).Replace("1.1.62\"}", "1.1.63\"}", StringComparison.Ordinal));

        key.Public.VerifyStatement(edited, signed.SignatureFile).Should().BeNull();
    }

    [Theory]
    // Signed as they are, and still refused: not the canonical form of their own content.
    [InlineData("{\"format\": \"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}")]
    [InlineData("{\"name\":\"DextorOS_1_1_62.iso\",\"format\":\"dextor-os-image-statement-v1\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}\n")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43.0,\"version\":\"1.1.62\"}")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":043,\"version\":\"1.1.62\"}")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS\\u005f1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256UPPER\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}")]
    // Other, missing or repeated keys, and another format.
    [InlineData("{\"extra\":1,\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"size\":43,\"version\":\"1.1.62\"}")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v1\",\"name\":\"DextorOS_1_1_62.iso\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}")]
    [InlineData("{\"format\":\"dextor-os-image-statement-v2\",\"name\":\"DextorOS_1_1_62.iso\",\"sha256\":\"S256\",\"sha512\":\"S512\",\"size\":43,\"version\":\"1.1.62\"}")]
    [InlineData("[{\"format\":\"dextor-os-image-statement-v1\"}]")]
    public void ANonCanonicalOrForeignStatementIsRefusedEvenWhenSigned(string template)
    {
        var key = TestSupport.TestReleaseKey.Shared;
        var text = template
            .Replace("S256UPPER", Convert.ToHexString(SHA256.HashData(Image)), StringComparison.Ordinal)
            .Replace("S256", Convert.ToHexStringLower(SHA256.HashData(Image)), StringComparison.Ordinal)
            .Replace("S512", Convert.ToHexStringLower(SHA512.HashData(Image)), StringComparison.Ordinal);
        var statement = Encoding.UTF8.GetBytes(text);

        key.Public.VerifyStatement(statement, key.SignStatementBytes(statement)).Should().BeNull();
    }

    [Fact]
    public void AStatementSignedUnderAnotherDomainIsRefused()
    {
        var key = TestSupport.TestReleaseKey.Shared;
        var statement = TestSupport.TestReleaseKey.StatementFor(Image).ToCanonicalBytes();
        var elsewhere = ImageSigningKey.EncodeSignatureFile(key.SignBytes(statement, "dextor/os-image/v2"));

        key.Public.VerifyStatement(statement, elsewhere).Should().BeNull();
    }

    [Fact]
    public void AStatementSignedByAnotherKeyIsRefused()
    {
        var signed = new TestSupport.TestReleaseKey("Other").SignImage(Image);

        TestSupport.TestReleaseKey.Shared.Public.VerifyStatement(signed.Statement, signed.SignatureFile).Should().BeNull();
        ImageSigningKey.Release.VerifyStatement(signed.Statement, signed.SignatureFile).Should().BeNull();
    }

    [Fact]
    public void TheSignatureFileIsBase64AndOneLineFeedAndNothingElse()
    {
        var key = TestSupport.TestReleaseKey.Shared;
        var signed = key.SignImage(Image);
        var text = Encoding.ASCII.GetString(signed.SignatureFile);
        text.Should().HaveLength(4501).And.EndWith("\n");

        byte[][] others =
        [
            [],
            Encoding.ASCII.GetBytes(text.TrimEnd('\n')),
            Encoding.ASCII.GetBytes(text.TrimEnd('\n') + "\r\n"),
            Encoding.ASCII.GetBytes(text + "\n"),
            Encoding.ASCII.GetBytes(" " + text[1..]),
            Convert.FromBase64String(text.TrimEnd('\n')),
        ];
        foreach (var other in others)
        {
            key.Public.VerifyStatement(signed.Statement, other).Should().BeNull();
        }
    }

    [Fact]
    public void TheOldEcdsaSignatureIsNotAcceptedInAnyForm()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var statement = TestSupport.TestReleaseKey.StatementFor(Image).ToCanonicalBytes();
        var der = ecdsa.SignData(Image, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        foreach (var old in new[] { der, Encoding.ASCII.GetBytes(Convert.ToBase64String(der) + "\n") })
        {
            ImageSigningKey.Release.VerifyStatement(statement, old).Should().BeNull();
            ImageSigningKey.DecodeSignatureFile(old).Should().BeNull();
        }
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public void TheImageMustHaveTheStatementsSizeAndBothDigests(int sizeOff, int sha256Off, int sha512Off)
    {
        var statement = TestSupport.TestReleaseKey.StatementFor(Image);
        var sha256 = SHA256.HashData(Image);
        var sha512 = SHA512.HashData(Image);
        sha256[0] ^= (byte)sha256Off;
        sha512[0] ^= (byte)sha512Off;

        statement.Describes(Image.LongLength + sizeOff, sha256, sha512).Should().BeFalse();
    }
}
