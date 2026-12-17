using DexTor.Release;
using DexTor.SessionHost;

namespace DexTor.Launcher.Tests;

/// <summary>What the session fixtures start with: their stick's image signed by the test key.</summary>
internal static class FixtureTrust
{
    /// <summary>
    /// Signs the fixture stick's image as creation leaves it - <c>system.img.statement.json</c>
    /// and its <c>.dxsig</c> beside <c>system.img</c> - and trusts the test key, with no cache
    /// on this computer and no network. The stand-in runtime is checked for its layout only: it is not QEMU, and
    /// some tests break its executable on purpose.
    /// </summary>
    public static SessionTrust SignStick(string usbRoot, TestReleaseKey? key = null)
    {
        key ??= TestReleaseKey.Shared;
        var image = Path.Combine(usbRoot, "DEXTOR", "system", "slot-a", "system.img");
        var signed = key.SignFile(image);
        File.WriteAllBytes(image + SystemImageTrust.StatementSuffix, signed.Statement);
        File.WriteAllBytes(image + SystemImageTrust.SignatureSuffix, signed.SignatureFile);
        return new SessionTrust(Offline(key, usbRoot), RuntimePins: null);
    }

    /// <summary>Trust in <paramref name="key"/> with an empty cache and no network.</summary>
    public static SystemImageTrust Offline(TestReleaseKey key, string scratchRoot, ISystemImageSignatureSource? published = null)
    {
        var emptyCache = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(scratchRoot))!, "no-host-cache-" + Guid.NewGuid().ToString("N"));
        return new SystemImageTrust(key.Public, () => emptyCache, published);
    }
}
