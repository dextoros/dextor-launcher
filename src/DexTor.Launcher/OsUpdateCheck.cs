using System.Text.Json;

using DexTor.Contracts;
using DexTor.Qemu;

namespace DexTor.Launcher;

/// <summary>What the release server offers right now, as far as it could be verified without downloading the image.</summary>
/// <param name="FileName">The image's file name from the release index, e.g. <c>DextorOS_1_1_50.iso</c>.</param>
/// <param name="Sha256">The image's SHA-256 from its release statement, which the release key signed.</param>
/// <param name="Version">The version the file name states, which the signed statement must state too.</param>
/// <param name="AcceptedByLedger">
/// False when <see cref="ImageVersionLedger"/> says this offer is older than an image this
/// computer has already verified - the download step would refuse it as a rollback.
/// </param>
public sealed record PublishedRelease(string FileName, string Sha256, ImageVersion? Version, bool AcceptedByLedger);

/// <summary>What is on a verified DexTor stick, as far as an update needs to know.</summary>
/// <param name="Version">From the stick's metadata, else from this computer's ledger by SHA-256, else null.</param>
public sealed record InstalledOsImage(
    string? Sha256,
    ImageVersion? Version,
    string? DataImageRelativePath,
    long DataImageSizeBytes,
    string? State = null,
    string? RequestId = null,
    string? VerifiedUtc = null,
    string? RestoredFromBackupId = null,
    string? RestoredStorageSha256 = null)
{
    /// <summary>The stick passed the provisioner's final verification.</summary>
    public bool IsReady => string.Equals(State, "ready", StringComparison.Ordinal);
}

public enum OsUpdateStatus
{
    /// <summary>No answer: offline, a server error, an unreadable index or signature, or nothing known about the stick.</summary>
    CannotCheck,

    /// <summary>The stick holds exactly the image the server offers.</summary>
    UpToDate,

    /// <summary>The server's image is not newer than the stick's, or would be refused as a rollback. Nothing is offered.</summary>
    NotOffered,

    /// <summary>The server has a newer image.</summary>
    UpdateAvailable
}

public sealed record OsUpdateDecision(OsUpdateStatus Status, ImageVersion? Installed = null, ImageVersion? Available = null)
{
    public bool IsAvailable => Status == OsUpdateStatus.UpdateAvailable;

    public static OsUpdateDecision CannotCheck { get; } = new(OsUpdateStatus.CannotCheck);
}

/// <summary>Decides whether a verified stick should be offered a newer DexTor OS.</summary>
/// <remarks>
/// A pure function of what the stick says and what the server says, so that every rule can be
/// tested without either. It never blocks starting: anything it cannot tell is
/// <see cref="OsUpdateStatus.CannotCheck"/>, and the wizard then goes on as if there were no check.
/// </remarks>
public static class OsUpdateCheck
{
    public static OsUpdateDecision Decide(ImageVersion? installedVersion, string? installedSha256, PublishedRelease? server)
    {
        if (server is null || !IsSha256(server.Sha256) || !IsSha256(installedSha256))
        {
            return OsUpdateDecision.CannotCheck;
        }

        // The SHA-256 is what the signed statement says of the server's image, and identifies it.
        if (string.Equals(server.Sha256, installedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new OsUpdateDecision(OsUpdateStatus.UpToDate, installedVersion ?? server.Version, server.Version);
        }

        if (installedVersion is not null)
        {
            if (server.Version is null)
            {
                // Another image under a name that states no version: older or newer cannot be told.
                return OsUpdateDecision.CannotCheck with { Installed = installedVersion };
            }

            return new OsUpdateDecision(
                server.Version > installedVersion && server.AcceptedByLedger
                    ? OsUpdateStatus.UpdateAvailable
                    : OsUpdateStatus.NotOffered,
                installedVersion,
                server.Version);
        }

        // A stick from before versions were recorded, on a computer that never verified its
        // image: all that is known is that the server's signed image is a different one. It is
        // offered unless this computer already knows the server's offer to be an old one.
        return new OsUpdateDecision(
            server.AcceptedByLedger ? OsUpdateStatus.UpdateAvailable : OsUpdateStatus.NotOffered,
            null,
            server.Version);
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    /// <summary>
    /// Reads what a stick's metadata says about its image and storage. Null when the metadata
    /// cannot be read; the stick itself is verified elsewhere (<c>DexTorUsbReadinessVerifier</c>).
    /// </summary>
    public static InstalledOsImage? ReadInstalled(string usbRoot, ImageVersionLedger? ledger = null)
    {
        try
        {
            byte[] bytes;
            // Through the guard, like every file on the stick: never a link's target.
            using (var stream = UsbPathGuard.Open(Path.GetFullPath(usbRoot), @"DEXTOR\metadata\device.json", FileAccess.Read, FileShare.Read))
            {
                if (stream.Length is 0 or > 1024 * 1024) return null;
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }

            return ParseInstalled(bytes, ledger);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or VmPrelaunchException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The same from the metadata's bytes. Version: the metadata field, else the ledger by SHA-256, else unknown.</summary>
    internal static InstalledOsImage? ParseInstalled(ReadOnlySpan<byte> deviceJson, ImageVersionLedger? ledger)
    {
        try
        {
            var reader = new Utf8JsonReader(deviceJson);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var sha256 = Text(root, "systemImageSha256");
            if (!IsSha256(sha256)) sha256 = null;
            var version = ImageVersion.TryParse(Text(root, "systemImageVersion"))
                ?? (sha256 is null ? null : ledger?.FindVersion(sha256));
            var size = root.TryGetProperty("dataImageSizeBytes", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
            var restoredFrom = root.TryGetProperty("storageRestoredFrom", out var from) && from.ValueKind == JsonValueKind.Object ? from : default;
            return new InstalledOsImage(
                sha256, version, Text(root, "dataImagePath"), size,
                Text(root, "state"),
                Text(root, "requestId"),
                Text(root, "verifiedUtc"),
                restoredFrom.ValueKind == JsonValueKind.Object ? Text(restoredFrom, "backupId") : null,
                restoredFrom.ValueKind == JsonValueKind.Object ? Text(restoredFrom, "sha256") : null);
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>
    /// The whole check for one stick: what it holds, what the server offers, and the decision.
    /// Never throws for a failed lookup - that is <see cref="OsUpdateStatus.CannotCheck"/>.
    /// </summary>
    public static async Task<OsUpdateDecision> CheckAsync(
        string usbRoot,
        Func<CancellationToken, Task<PublishedRelease?>> queryServer,
        ImageVersionLedger? ledger,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var installed = ReadInstalled(usbRoot, ledger);
            if (installed?.Sha256 is null) return OsUpdateDecision.CannotCheck;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            var server = await queryServer(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            return Decide(installed.Version, installed.Sha256, server);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // No network, a slow server, a broken answer: the person starts what they have.
            return OsUpdateDecision.CannotCheck;
        }
    }
}
