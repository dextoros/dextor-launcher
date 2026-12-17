using System.Reflection;
using System.Runtime.CompilerServices;

using DexTor.Release;

using FluentAssertions;

using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The key the tests sign their images with can never be the key the product trusts.
/// </summary>
/// <remarks>
/// Fixture sticks, download tests and provisioner tests all sign with
/// <see cref="TestReleaseKey"/>. That works only because a test hands its key to the class
/// under test; the product itself has no way to name a key but the release key.
/// </remarks>
public sealed class TestKeyIsolationTests
{
    [Fact]
    public void OnlyTheReleaseKeyCanBeNamedOutsideTheReleaseAssemblyAndTheTests()
    {
        var type = typeof(ImageSigningKey);

        type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Should().BeEmpty();
        type.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.ReturnType == type)
            .Select(method => method.Name)
            .Should().Equal(["get_Release"], "any other public way to make a key could be given a key of someone else");
        type.Assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .Should().OnlyContain(name => name.EndsWith(".Tests", StringComparison.Ordinal), "only test assemblies may make a test key");
    }

    [Fact]
    public void AKeyOtherThanTheReleaseKeyIsMadeOnlyThroughAnInternalFactory()
    {
        var factory = typeof(ImageSigningKey).GetMethod("FromPublicKey", BindingFlags.NonPublic | BindingFlags.Static);

        factory.Should().NotBeNull("the test key is made through it");
        factory!.IsAssembly.Should().BeTrue("internal to DexTor.Release, visible to the test assemblies only");
    }

    [Fact]
    public void TheProductTrustsTheReleaseKeyWhenItIsGivenNoOther()
    {
        var signed = TestReleaseKey.Shared.SignImage([1, 2, 3]);

        TestReleaseKey.Shared.Public.VerifyStatement(signed.Statement, signed.SignatureFile).Should().NotBeNull();
        ImageSigningKey.Release.VerifyStatement(signed.Statement, signed.SignatureFile).Should().BeNull();
        using var client = new HttpClient();
        new LiveImagePreparationService(client, signingKey: null, new ImageVersionLedger(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())))
            .SigningKeyDescription.Should().Be($"{ImageSigningKey.Release.Name} · {ImageSigningKey.Release.ShortFingerprint}");
    }
}
