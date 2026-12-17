using System.Security.Cryptography;
using System.Text.Json;

namespace DexTor.Provisioner;

public sealed record UsbPayloadVerificationResult(
    string SystemImagePath,
    string DataImagePath,
    string SystemImageSha256,
    long DataImageSizeBytes);

public static class UsbPayloadVerifier
{
    /// <summary>A field without a value is left out, so a stick without a version reads as before.</summary>
    private static readonly JsonSerializerOptions MetadataJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static UsbPayloadVerificationResult Verify(
        string dataRoot,
        string expectedSystemImageSha256,
        long expectedDataImageSizeBytes,
        Action<long, long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedRoot = Path.GetFullPath(dataRoot);
        var systemImagePath = Path.Combine(normalizedRoot, "DEXTOR", "system", "slot-a", "system.img");
        var dataImagePath = Path.Combine(normalizedRoot, "DEXTOR", "storage", "data.img");
        if (!File.Exists(systemImagePath))
        {
            throw new IOException("The system image is missing from the USB after writing.");
        }

        // Read from the stick, not from the Windows cache the copy may still sit in.
        var actualHash = UnbufferedFile.Sha256(systemImagePath, progress, cancellationToken);
        if (!string.Equals(actualHash, expectedSystemImageSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The system image hash does not match after writing to USB.");
        }

        if (!File.Exists(dataImagePath) || new FileInfo(dataImagePath).Length != expectedDataImageSizeBytes)
        {
            throw new IOException("The private data image has an unexpected size after writing to USB.");
        }

        using (var dataImage = new FileStream(
            dataImagePath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None,
            4096,
            FileOptions.WriteThrough))
        {
            if (dataImage.Length > 0)
            {
                dataImage.Position = dataImage.Length - 1;
                var lastByte = dataImage.ReadByte();
                dataImage.Position = dataImage.Length - 1;
                dataImage.WriteByte(checked((byte)lastByte));
            }

            DurableFlush.Flush(dataImage);
        }

        VerifyVolumeIo(normalizedRoot);
        return new UsbPayloadVerificationResult(
            systemImagePath,
            dataImagePath,
            actualHash,
            expectedDataImageSizeBytes);
    }

    public static void MarkReady(
        string dataRoot,
        Guid requestId,
        UsbPayloadVerificationResult verification,
        string? systemImageVersion = null,
        string? systemImageFileName = null,
        string? restoredFromBackupId = null,
        string? restoredStorageSha256 = null)
    {
        var metadataDirectory = Path.Combine(Path.GetFullPath(dataRoot), "DEXTOR", "metadata");
        Directory.CreateDirectory(metadataDirectory);
        var metadataPath = Path.Combine(metadataDirectory, "device.json");
        var partialPath = metadataPath + ".partial";
        // The version and file name are what the launcher read from the published file name;
        // only a well-formed pair is recorded, and a stick without them is as valid as before.
        var version = DexTor.Contracts.ImageVersion.TryParse(systemImageVersion)?.ToString();
        var fileName = DexTor.Contracts.ImageFileName.IsAcceptable(systemImageFileName) ? systemImageFileName : null;
        var json = JsonSerializer.Serialize(new
        {
            state = "ready",
            format = 3,
            requestId,
            systemImageSha256 = verification.SystemImageSha256,
            systemImageVersion = version,
            systemImageFileName = fileName,
            systemImagePath = @"DEXTOR\system\slot-a\system.img",
            dataImagePath = @"DEXTOR\storage\data.img",
            dataImageSizeBytes = verification.DataImageSizeBytes,
            storageState = "storage_not_initialized",
            dataImageValidDataExtended = true,
            // Which copy on the PC the storage was put back from, once that was verified: a
            // launcher that still holds that copy can see here that it is no longer needed.
            storageRestoredFrom = restoredFromBackupId is null || restoredStorageSha256 is null
                ? null
                : new { backupId = restoredFromBackupId, sha256 = restoredStorageSha256.ToLowerInvariant() },
            verifiedUtc = DateTimeOffset.UtcNow
        }, MetadataJson);
        File.WriteAllText(partialPath, json);
        using (var metadata = new FileStream(partialPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _ = JsonDocument.Parse(metadata);
        }

        File.Move(partialPath, metadataPath, true);
        using var readyMetadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
        if (!string.Equals(
            readyMetadata.RootElement.GetProperty("state").GetString(),
            "ready",
            StringComparison.Ordinal))
        {
            throw new IOException("DexTor USB metadata could not be verified.");
        }
    }

    private static void VerifyVolumeIo(string dataRoot)
    {
        var probePath = Path.Combine(dataRoot, $".dextor-verify-{Guid.NewGuid():N}.tmp");
        var expected = RandomNumberGenerator.GetBytes(4096);
        try
        {
            using (var probe = new FileStream(
                probePath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                4096,
                FileOptions.WriteThrough))
            {
                probe.Write(expected);
                DurableFlush.Flush(probe);
                probe.Position = 0;
                var actual = new byte[expected.Length];
                probe.ReadExactly(actual);
                if (!actual.AsSpan().SequenceEqual(expected))
                {
                    throw new IOException("The USB data volume failed its read-back test.");
                }
            }
        }
        finally
        {
            File.Delete(probePath);
        }
    }
}
