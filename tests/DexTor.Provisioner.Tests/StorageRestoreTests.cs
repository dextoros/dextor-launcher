using System.Security.Cryptography;
using System.Text.Json;

using DexTor.Contracts;
using FluentAssertions;
using Xunit;

namespace DexTor.Provisioner.Tests;

/// <summary>
/// An update keeps Secure Storage: the elevated provisioner accepts only a verified copy from
/// the launcher's backup folder, puts it back into the new data.img, and the stick is ready
/// only when the file on it hashes to what was saved.
/// </summary>
public sealed class StorageRestoreTests : IDisposable
{
    private const int Block = 64 * 1024;
    private const int ImageLength = 3 * 1024 * 1024 + 123;
    private static readonly UsbPhysicalIdentity Identity = new(7, "USB-UNIQUE", "SERIAL-1", 32L * 1024 * 1024 * 1024, "USB", "Test stick", false, false, false);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "dextor-restore-tests-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _image;

    public StorageRestoreTests()
    {
        Directory.CreateDirectory(StickRoot);
        _image = new byte[ImageLength];
        RandomNumberGenerator.Fill(_image.AsSpan(0, 5000));
        RandomNumberGenerator.Fill(_image.AsSpan(Block * 20 + 17, Block * 3));
        RandomNumberGenerator.Fill(_image.AsSpan(ImageLength - 100, 100));
        _image[ImageLength - 1] |= 1;
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch (IOException) { }
    }

    private string DexTorRoot => Path.Combine(_temp, "DexTor");

    private string BackupRoot => DexTorStorage.StorageBackupUnder(DexTorRoot);

    private string StickRoot => Path.Combine(_temp, "stick");

    private string DataImagePath => Path.Combine(StickRoot, "DEXTOR", "storage", "data.img");

    private string DeviceJsonPath => Path.Combine(StickRoot, "DEXTOR", "metadata", "device.json");

    private StorageBackupResult MakeBackup()
    {
        using var source = new MemoryStream(_image, writable: false);
        return StorageBackupStore.Create(
            source,
            BackupRoot,
            new StorageBackupDevice(Identity.UniqueId, Identity.SerialNumber, Identity.CapacityBytes),
            options: new StorageBackupOptions { BlockSizeBytes = Block, FreeSpace = _ => long.MaxValue, MinimumFreeBytes = 0 });
    }

    private static UsbProvisioningRequest Request(string? manifestPath, string? manifestSha256 = "auto", long size = ImageLength)
    {
        if (manifestSha256 == "auto")
        {
            manifestSha256 = manifestPath is not null && File.Exists(manifestPath)
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(manifestPath)))
                : null;
        }

        return new UsbProvisioningRequest(
            Guid.NewGuid(), Identity, @"C:\image.iso", new string('a', 64), size, true,
            StorageBackupManifestPath: manifestPath,
            StorageBackupManifestSha256: manifestSha256);
    }

    /// <summary>The stick as the provisioner leaves it just before the storage is put back.</summary>
    private void WriteFreshStick(long dataImageSize = ImageLength)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DataImagePath)!);
        DataImageAllocator.Create(DataImagePath, dataImageSize, null, CancellationToken.None);
        var system = Path.Combine(StickRoot, "DEXTOR", "system", "slot-a", "system.img");
        Directory.CreateDirectory(Path.GetDirectoryName(system)!);
        File.WriteAllText(system, "verified system");
        Directory.CreateDirectory(Path.GetDirectoryName(DeviceJsonPath)!);
        File.WriteAllText(DeviceJsonPath, JsonSerializer.Serialize(new { state = "verifying", format = 3 }));
    }

    private string DeviceState()
    {
        using var metadata = JsonDocument.Parse(File.ReadAllText(DeviceJsonPath));
        return metadata.RootElement.GetProperty("state").GetString()!;
    }

    [Fact]
    public void TheStorageComesBackByteForByteAtTheSameSizeAndOnlyThenTheStickIsReady()
    {
        var backup = MakeBackup();
        WriteFreshStick();

        string restoredSha;
        using (var kept = StorageRestorer.Open(Request(backup.ManifestPath), BackupRoot)!)
        {
            restoredSha = StorageRestorer.RestoreAndVerify(kept, StickRoot);
        }

        DeviceState().Should().Be("verifying", "restoring alone never marks the stick ready");
        File.ReadAllBytes(DataImagePath).AsSpan().SequenceEqual(_image).Should().BeTrue();
        restoredSha.Should().Be(Convert.ToHexStringLower(SHA256.HashData(_image))).And.Be(backup.Manifest!.Sha256);

        var system = Path.Combine(StickRoot, "DEXTOR", "system", "slot-a", "system.img");
        var verification = UsbPayloadVerifier.Verify(StickRoot, IsoBootPayloadExtractor.ComputeSha256(system), ImageLength);
        UsbPayloadVerifier.MarkReady(StickRoot, Guid.NewGuid(), verification, "1.1.50", "DextorOS_1_1_50.iso");

        File.ReadAllBytes(DataImagePath).AsSpan().SequenceEqual(_image).Should().BeTrue("the final check does not change a byte");
        using var metadata = JsonDocument.Parse(File.ReadAllText(DeviceJsonPath));
        var root = metadata.RootElement;
        root.GetProperty("state").GetString().Should().Be("ready");
        root.GetProperty("format").GetInt32().Should().Be(3);
        root.GetProperty("dataImagePath").GetString().Should().Be(@"DEXTOR\storage\data.img");
        root.GetProperty("dataImageSizeBytes").GetInt64().Should().Be(ImageLength);
        root.GetProperty("dataImageValidDataExtended").GetBoolean().Should().BeTrue();
        root.GetProperty("systemImageVersion").GetString().Should().Be("1.1.50");
        root.GetProperty("systemImageFileName").GetString().Should().Be("DextorOS_1_1_50.iso");
        // The copy is the launcher's to delete, after it has seen the result.
        File.Exists(backup.ManifestPath!).Should().BeTrue();
    }

    [Fact]
    public void AStickWhoseStorageDoesNotHashToTheSavedOneIsNotMarkedReadyAndTheCopyIsKept()
    {
        var backup = MakeBackup();
        WriteFreshStick();
        using var kept = StorageRestorer.Open(Request(backup.ManifestPath), BackupRoot)!;

        var act = () => StorageRestorer.RestoreAndVerify(kept, StickRoot, readBack: (path, progress, token) =>
        {
            // The stick returned something else than what was written to it.
            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Position = Block * 20 + 100;
                var value = file.ReadByte();
                file.Position = Block * 20 + 100;
                file.WriteByte((byte)(value ^ 0x40));
            }

            return UnbufferedFile.Sha256(path, progress, token);
        });

        var failure = act.Should().Throw<StorageRestoreException>().Which;
        HybridUsbProvisioner.ClassifyByKind(failure).Should().Be(UsbProvisioningFailure.StorageRestoreFailed);
        DeviceState().Should().Be("verifying");
        File.Exists(backup.ManifestPath!).Should().BeTrue();
        StorageBackupStore.FindPending(BackupRoot).Should().ContainSingle();
        StorageBackupStore.VerifyBackup(Path.GetDirectoryName(backup.ManifestPath!)!).Sha256.Should().Be(backup.Manifest!.Sha256);
    }

    [Fact]
    public void ANewStorageFileOfAnotherSizeIsNotWrittenInto()
    {
        var backup = MakeBackup();
        WriteFreshStick(ImageLength + Block);
        using var kept = StorageRestorer.Open(Request(backup.ManifestPath), BackupRoot)!;

        var act = () => StorageRestorer.RestoreAndVerify(kept, StickRoot);

        act.Should().Throw<StorageRestoreException>();
        new FileInfo(DataImagePath).Length.Should().Be(ImageLength + Block, "the file is never resized");
        File.ReadAllBytes(DataImagePath).Should().OnlyContain(value => value == 0);
        DeviceState().Should().Be("verifying");
    }

    [Fact]
    public void AMissingStorageFileIsNotCreatedByTheRestore()
    {
        var backup = MakeBackup();
        Directory.CreateDirectory(Path.GetDirectoryName(DataImagePath)!);
        using var kept = StorageRestorer.Open(Request(backup.ManifestPath), BackupRoot)!;

        var act = () => StorageRestorer.RestoreAndVerify(kept, StickRoot);

        act.Should().Throw<IOException>();
        File.Exists(DataImagePath).Should().BeFalse();
    }

    [Fact]
    public void ARequestWithoutABackupRestoresNothing()
    {
        StorageRestorer.Open(Request(null, null), BackupRoot).Should().BeNull();
    }

    [Fact]
    public void AManifestOutsideTheBackupFolderIsRefused()
    {
        var backup = MakeBackup();
        var elsewhere = Path.Combine(_temp, "elsewhere", backup.Manifest!.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        Directory.Move(Path.GetDirectoryName(backup.ManifestPath!)!, elsewhere);
        var moved = Path.Combine(elsewhere, StorageBackupStore.ManifestFileName);

        foreach (var path in new[]
                 {
                     moved,
                     Path.Combine(BackupRoot, "..", "elsewhere", backup.Manifest.Id, StorageBackupStore.ManifestFileName),
                     Path.Combine(BackupRoot, StorageBackupStore.ManifestFileName)
                 })
        {
            var act = () => StorageRestorer.Open(Request(path, new string('a', 64)), BackupRoot);

            var failure = act.Should().Throw<StorageBackupException>().Which;
            failure.Failure.Should().Be(StorageBackupFailure.InvalidLocation, path);
            HybridUsbProvisioner.ClassifyByKind(failure).Should().Be(UsbProvisioningFailure.StorageBackupInvalid);
        }
    }

    [Fact]
    public void WithoutABackupFolderForThisStartABackupIsRefused()
    {
        var backup = MakeBackup();

        var act = () => StorageRestorer.Open(Request(backup.ManifestPath), null);

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.InvalidLocation);
    }

    [Fact]
    public void AManifestThatIsNotTheOneTheRequestWasMadeForIsRefused()
    {
        var backup = MakeBackup();

        var changed = () => StorageRestorer.Open(Request(backup.ManifestPath, new string('b', 64)), BackupRoot);
        var unbound = () => StorageRestorer.Open(Request(backup.ManifestPath, null), BackupRoot);
        var hashOnly = () => StorageRestorer.Open(Request(null, new string('b', 64)), BackupRoot);

        changed.Should().Throw<StorageBackupException>();
        unbound.Should().Throw<StorageBackupException>();
        hashOnly.Should().Throw<StorageBackupException>();
    }

    [Fact]
    public void ACopyThatIsNotVerifiedIsRefused()
    {
        var backup = MakeBackup();
        StorageBackupStore.MarkState(backup.ManifestPath!, StorageBackupStore.StateCopying);

        var act = () => StorageRestorer.Open(Request(backup.ManifestPath), BackupRoot);

        act.Should().Throw<StorageBackupException>();
    }

    [Fact]
    public void ACopyOfAnotherSizeThanTheNewStorageFileIsRefused()
    {
        var backup = MakeBackup();

        var act = () => StorageRestorer.Open(Request(backup.ManifestPath, size: ImageLength + 1), BackupRoot);

        act.Should().Throw<StorageBackupException>();
    }

    [Fact]
    public void ADamagedCopyIsRefusedBeforeAnythingIsErased()
    {
        var backup = MakeBackup();
        var blocks = Path.Combine(Path.GetDirectoryName(backup.ManifestPath!)!, StorageBackupStore.BlocksFileName);
        var bytes = File.ReadAllBytes(blocks);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(blocks, bytes);

        var act = () => StorageRestorer.Open(Request(backup.ManifestPath), BackupRoot);

        var failure = act.Should().Throw<StorageBackupException>().Which;
        failure.Failure.Should().Be(StorageBackupFailure.VerificationFailed);
        HybridUsbProvisioner.ClassifyByKind(failure).Should().Be(UsbProvisioningFailure.StorageBackupInvalid);
    }

    [Fact]
    public void TheCopyCannotBeReplacedWhileItIsHeldForTheRestore()
    {
        var backup = MakeBackup();
        var blocks = Path.Combine(Path.GetDirectoryName(backup.ManifestPath!)!, StorageBackupStore.BlocksFileName);

        using var kept = StorageRestorer.Open(Request(backup.ManifestPath), BackupRoot)!;

        var replace = () => File.WriteAllBytes(blocks, [1, 2, 3]);
        var delete = () => File.Delete(blocks);
        replace.Should().Throw<IOException>();
        delete.Should().Throw<IOException>();
    }

    [Fact]
    public void TheBackupFolderIsTheOneBesideTheRequestOfThisStart()
    {
        var id = Guid.NewGuid().ToString("N");

        StorageRestorer.BackupRootFor(Path.Combine(DexTorRoot, "Provisioning", id, "request.json")).Should().Be(BackupRoot);
        StorageRestorer.BackupRootFor(Path.Combine(DexTorRoot, "Elsewhere", id, "request.json")).Should().BeNull();
        StorageRestorer.BackupRootFor(Path.Combine(DexTorRoot, "Provisioning", "not-an-id", "request.json")).Should().BeNull();
        StorageRestorer.BackupRootFor("request.json").Should().BeNull();
        StorageRestorer.BackupRootFor(null).Should().BeNull();
    }

    [Fact]
    public void AStorageThatDoesNotFitBesideTheNewImageIsItsOwnFailure()
    {
        HybridUsbProvisioner.ClassifyByKind(new StorageDoesNotFitException()).Should().Be(UsbProvisioningFailure.StorageDoesNotFit);
        HybridUsbProvisioner.ClassifyByKind(new IOException("anything else")).Should().BeNull();
    }

    [Fact]
    public void AStickCreatedWithoutAVersionHasNoVersionFields()
    {
        WriteFreshStick();
        var system = Path.Combine(StickRoot, "DEXTOR", "system", "slot-a", "system.img");
        var verification = UsbPayloadVerifier.Verify(StickRoot, IsoBootPayloadExtractor.ComputeSha256(system), ImageLength);

        UsbPayloadVerifier.MarkReady(StickRoot, Guid.NewGuid(), verification, "not a version", @"..\evil.iso");

        using var metadata = JsonDocument.Parse(File.ReadAllText(DeviceJsonPath));
        metadata.RootElement.GetProperty("state").GetString().Should().Be("ready");
        metadata.RootElement.TryGetProperty("systemImageVersion", out _).Should().BeFalse();
        metadata.RootElement.TryGetProperty("systemImageFileName", out _).Should().BeFalse();
    }

    private UsbPayloadVerificationResult VerifyStick()
    {
        var system = Path.Combine(StickRoot, "DEXTOR", "system", "slot-a", "system.img");
        return UsbPayloadVerifier.Verify(StickRoot, IsoBootPayloadExtractor.ComputeSha256(system), ImageLength);
    }

    private (string? BackupId, string? Sha256) RestoredFrom()
    {
        using var metadata = JsonDocument.Parse(File.ReadAllText(DeviceJsonPath));
        return metadata.RootElement.TryGetProperty("storageRestoredFrom", out var from)
            ? (from.GetProperty("backupId").GetString(), from.GetProperty("sha256").GetString())
            : (null, null);
    }

    [Fact]
    public async Task TheStickIsMarkedReadyOnlyAfterTheStorageWasRestoredReadBackAndEverythingChecked()
    {
        var backup = MakeBackup();
        WriteFreshStick();
        var order = new List<string>();
        var request = Request(backup.ManifestPath);
        using var kept = StorageRestorer.Open(request, BackupRoot)!;
        order.Add("copy-verified");

        var (_, restoredSha) = await StorageRestorer.RestoreVerifyAndMarkReadyAsync(
            request,
            StickRoot,
            kept,
            () =>
            {
                order.Add("check-written");
                DeviceState().Should().Be("verifying", "nothing is ready before the final check");
                File.ReadAllBytes(DataImagePath).AsSpan().SequenceEqual(_image).Should().BeTrue("the storage is back before the final check");
                return Task.FromResult(VerifyStick());
            },
            stage => order.Add(stage.ToString()),
            readBack: (path, progress, token) =>
            {
                order.Add("read-back");
                DeviceState().Should().Be("verifying");
                return UnbufferedFile.Sha256(path, progress, token);
            });

        order.Should().Equal("copy-verified", "RestoringPrivateStorage", "read-back", "check-written");
        DeviceState().Should().Be("ready");
        restoredSha.Should().Be(backup.Manifest!.Sha256);
        // What a launcher finds on this stick if anything after this point fails - no drive
        // letter, a lost result, a killed launcher: the stick itself names the copy.
        RestoredFrom().Should().Be((backup.Manifest.Id, backup.Manifest.Sha256));
    }

    [Fact]
    public async Task ARestoreThatDoesNotReadBackRightNeverReachesTheFinalCheckOrReady()
    {
        var backup = MakeBackup();
        WriteFreshStick();
        var request = Request(backup.ManifestPath);
        using var kept = StorageRestorer.Open(request, BackupRoot)!;
        var checkedWritten = false;

        var act = () => StorageRestorer.RestoreVerifyAndMarkReadyAsync(
            request, StickRoot, kept,
            () =>
            {
                checkedWritten = true;
                return Task.FromResult(VerifyStick());
            },
            readBack: (_, _, _) => new string('0', 64));

        // It throws: there is no return value, so no restore hash can reach a result.
        await act.Should().ThrowAsync<StorageRestoreException>();
        checkedWritten.Should().BeFalse();
        DeviceState().Should().Be("verifying");
        RestoredFrom().Should().Be(((string?)null, (string?)null));
        StorageBackupStore.FindPending(BackupRoot).Should().ContainSingle();
    }

    [Fact]
    public async Task AFinalCheckThatFailsAfterAGoodRestoreStillLeavesTheStickUnmarked()
    {
        var backup = MakeBackup();
        WriteFreshStick();
        var request = Request(backup.ManifestPath);
        using var kept = StorageRestorer.Open(request, BackupRoot)!;

        var act = () => StorageRestorer.RestoreVerifyAndMarkReadyAsync(
            request, StickRoot, kept, () => throw new IOException("The system image hash does not match after writing to USB."));

        await act.Should().ThrowAsync<IOException>();
        DeviceState().Should().Be("verifying");
        RestoredFrom().Should().Be(((string?)null, (string?)null));
    }

    [Fact]
    public async Task AStickCreatedWithoutAKeptStorageNamesNoCopy()
    {
        WriteFreshStick();

        var (_, restoredSha) = await StorageRestorer.RestoreVerifyAndMarkReadyAsync(
            Request(null, null), StickRoot, null, () => Task.FromResult(VerifyStick()));

        restoredSha.Should().BeNull();
        DeviceState().Should().Be("ready");
        RestoredFrom().Should().Be(((string?)null, (string?)null));
    }

    [Fact]
    public void TheResultSaysTheDiskIsUnchangedOnlyWhenItIsToldSo()
    {
        var plain = UsbProvisioningSerializer.DeserializeResult(UsbProvisioningSerializer.SerializeResult(
            new UsbProvisioningResult(Guid.NewGuid(), UsbProvisioningStatus.Rejected, "no")))!;
        var stated = UsbProvisioningSerializer.DeserializeResult(UsbProvisioningSerializer.SerializeResult(
            new UsbProvisioningResult(Guid.NewGuid(), UsbProvisioningStatus.Rejected, "no", DiskUnchanged: true)))!;
        var older = UsbProvisioningSerializer.DeserializeResult("{\"requestId\":\"" + Guid.NewGuid() + "\",\"status\":0,\"message\":\"no\"}")!;

        plain.DiskUnchanged.Should().BeFalse();
        stated.DiskUnchanged.Should().BeTrue();
        older.DiskUnchanged.Should().BeFalse("a result that does not say is never read as unchanged");
    }

    [Fact]
    public void TheRequestCarriesTheUpdateFieldsAndAnOlderRequestStillReads()
    {
        var request = Request(Path.Combine(BackupRoot, new string('0', 32), "manifest.json"), new string('c', 64)) with
        {
            SystemImageVersion = "1.1.50",
            SystemImageFileName = "DextorOS_1_1_50.iso"
        };

        var roundTrip = UsbProvisioningSerializer.DeserializeRequest(UsbProvisioningSerializer.SerializeRequest(request))!;
        roundTrip.Should().Be(request);

        var older = UsbProvisioningSerializer.DeserializeRequest(
            UsbProvisioningSerializer.SerializeRequest(new UsbProvisioningRequest(Guid.NewGuid(), Identity, @"C:\image.iso", new string('a', 64), 5, true)))!;
        older.StorageBackupManifestPath.Should().BeNull();
        older.SystemImageVersion.Should().BeNull();

        var result = UsbProvisioningSerializer.DeserializeResult(UsbProvisioningSerializer.SerializeResult(
            new UsbProvisioningResult(request.RequestId, UsbProvisioningStatus.Complete, "ok", RestoredStorageSha256: new string('d', 64))))!;
        result.RestoredStorageSha256.Should().Be(new string('d', 64));
    }
}
