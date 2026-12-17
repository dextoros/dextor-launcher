using DexTor.Contracts;
using DexTor.Creator;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>
/// The update that keeps Secure Storage, as a sequence: nothing is erased without a verified
/// copy, and the copy is deleted only after a verified restore. No disk is touched: the stick's
/// storage is a stream and the provisioner a delegate.
/// </summary>
public sealed class StorageKeepingUpdateTests : IDisposable
{
    private const long Gigabyte = 1024L * 1024 * 1024;
    private const long StorageSize = 2 * Gigabyte;
    private const long DiskSize = 32 * Gigabyte;
    private static readonly UsbPhysicalIdentity Identity = new(7, "USB-UNIQUE", "SERIAL-1", DiskSize, "USB", "Test stick", false, false, false);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "dextor-keep-update-" + Guid.NewGuid().ToString("N"));
    private readonly string _usbRoot;
    private readonly string _imagePath;
    private readonly List<string> _events = [];
    private SparseImage _storage = SparseImage.WithData(StorageSize);
    private IReadOnlyList<UsbDriveSnapshot> _drives;
    private Func<UsbDriveSnapshot, LiveImagePreparationResult, UsbStorageKeep, CreatorActionService.CreateUsbResult>? _provision;
    private bool _sessionHeldElsewhere;
    private bool _sessionHeld;
    private bool _storageOpen;
    private bool _recovering;
    private const string StickRequestId = "5b0c7d0e-1111-2222-3333-444455556666";
    private const string StickVerifiedUtc = "2026-11-01T10:00:00+00:00";

    /// <summary>What the stick's device.json says when it is read; replaced to model a stick that was rewritten.</summary>
    private InstalledOsImage _installed = new(
        new string('a', 64), ImageVersion.TryParse("1.1.49"), @"DEXTOR\storage\data.img", StorageSize,
        State: "ready", RequestId: StickRequestId, VerifiedUtc: StickVerifiedUtc);
    private StorageBackupOptions _backupOptions = new() { FreeSpace = _ => long.MaxValue, MinimumFreeBytes = 0 };

    public StorageKeepingUpdateTests()
    {
        _usbRoot = Path.Combine(_temp, "stick");
        Directory.CreateDirectory(_usbRoot);
        _imagePath = Path.Combine(_temp, "DextorOS_1_1_50.iso");
        File.WriteAllBytes(_imagePath, new byte[4096]);
        _drives = [new UsbDriveSnapshot(_usbRoot, "DEXTOR", "NTFS", DiskSize, DiskSize / 2, true, true, Identity)];
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch (IOException) { }
    }

    private string BackupRoot => Path.Combine(_temp, "DexTor", "storage-backup");

    private LiveImagePreparationResult Image => new(true, "https://dextoros.com/public/DextorOS_1_1_50.iso", _imagePath, new string('b', 64), 2 * Gigabyte);

    private StorageKeepingUpdate Update() => new()
    {
        BackupRoot = BackupRoot,
        InspectDrives = _ => Task.FromResult(_drives),
        ReadInstalled = _ => _installed,
        AcquireSession = _ =>
        {
            if (_sessionHeldElsewhere) throw new InvalidOperationException("DexTor is already running from this device.");
            _sessionHeld = true;
            _events.Add("session");
            return new Release(() => _sessionHeld = false);
        },
        OpenDataImage = (_, _) =>
        {
            _events.Add("open");
            _storageOpen = true;
            return _storage.Open(() => _storageOpen = false);
        },
        BackupOptions = _backupOptions,
        Provision = (usb, image, keep, progress) =>
        {
            _events.Add("provision");
            if (!_recovering) _sessionHeld.Should().BeTrue("the session is held until the stick is written");
            _storageOpen.Should().BeFalse("the storage is closed before the stick is erased");
            usb.PhysicalIdentity.Should().Be(Identity);
            progress.Report(new CreatorActionService.CreatorStepProgress(CreatorStep.WriteSystemImage, CreatorActionService.CreatorStepStatus.Info));
            return Task.FromResult((_provision ?? RestoreFaithfully)(usb, image, keep));
        }
    };

    /// <summary>A provisioner that puts back exactly what the copy holds and reports its hash.</summary>
    private CreatorActionService.CreateUsbResult RestoreFaithfully(UsbDriveSnapshot usb, LiveImagePreparationResult image, UsbStorageKeep keep)
    {
        string? restored = null;
        if (keep.BackupManifestPath is { } manifestPath)
        {
            // What the erase depends on: a verified copy, on disk, that rebuilds the storage.
            var manifest = StorageBackupStore.VerifyBackup(Path.GetDirectoryName(manifestPath)!);
            manifest.State.Should().Be(StorageBackupStore.StateVerified);
            restored = manifest.Sha256;
        }

        return new CreatorActionService.CreateUsbResult(true, usb.RootPath, new CreatorTransaction(CreatorStep.Complete), RestoredStorageSha256: restored);
    }

    private static CreatorActionService.CreateUsbResult Failed(UsbDriveSnapshot usb, string safetyKey, string errorKey = "launcher.create.error.device.disappeared") =>
        new(false, usb.RootPath, CreatorActionService.CreateTransaction(), "failed", CreatorStep.FormatUsb, errorKey, ErrorSafetyMessageKey: safetyKey,
            UsbProvenUnchanged: safetyKey == StorageKeepingUpdate.UnchangedSafetyKey);

    /// <summary>The stick as a rewrite leaves it when it stops half-way: no longer the stick the copy was made from.</summary>
    private void StickWasErased() => _installed = _installed with { State = "verifying", RequestId = Guid.NewGuid().ToString(), VerifiedUtc = null };

    private async Task<(OsUpdateResult Result, List<OsUpdatePhase> Phases)> RunAsync(CancellationToken cancellationToken = default)
    {
        var phases = new List<OsUpdatePhase>();
        var result = await Update().UpdateAsync(_usbRoot, Image, new Inline<OsUpdateProgress>(update =>
        {
            if (phases.Count == 0 || phases[^1] != update.Phase) phases.Add(update.Phase);
        }), cancellationToken);
        return (result, phases);
    }

    private string[] BackupFolders() => Directory.Exists(BackupRoot) ? Directory.GetDirectories(BackupRoot) : [];

    [Fact]
    public async Task TheStorageIsSavedVerifiedRestoredAndOnlyThenTheCopyIsDeleted()
    {
        UsbStorageKeep? kept = null;
        _provision = (usb, image, keep) =>
        {
            kept = keep;
            BackupFolders().Should().ContainSingle("the copy exists while the stick is rewritten");
            return RestoreFaithfully(usb, image, keep);
        };

        var (result, phases) = await RunAsync();

        result.Success.Should().BeTrue();
        result.BackupKept.Should().BeFalse();
        _events.Should().Equal("session", "open", "provision");
        phases.Should().Equal(OsUpdatePhase.Checking, OsUpdatePhase.SavingStorage, OsUpdatePhase.WritingUsb, OsUpdatePhase.Complete);
        kept!.DataImageSizeBytes.Should().Be(StorageSize, "the storage keeps its exact size");
        kept.BackupManifestPath.Should().StartWith(BackupRoot);
        BackupFolders().Should().BeEmpty("the copy is deleted after the verified restore");
        _sessionHeld.Should().BeFalse();
    }

    [Fact]
    public async Task ARewriteThatFailedKeepsTheCopy()
    {
        _provision = (usb, _, _) =>
        {
            StickWasErased();
            return Failed(usb, "launcher.create.error.safety.possibly_modified");
        };

        var (result, _) = await RunAsync();

        result.Success.Should().BeFalse();
        result.UsbChanged.Should().BeTrue();
        result.BackupKept.Should().BeTrue();
        result.ErrorMessageKey.Should().Be("launcher.create.error.device.disappeared");
        BackupFolders().Should().ContainSingle().Which.Should().Be(result.BackupDirectory);
        var pending = Update().FindPending().Should().ContainSingle().Subject;
        StorageBackupStore.VerifyBackup(pending.Directory).Sha256.Should().Be(pending.Manifest.Sha256);
        pending.Manifest.Source.Should().Be(new StorageBackupSource(StickRequestId, StickVerifiedUtc), "what the stick said when the copy was made");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task ASuccessWithoutTheRestoredHashIsNotARestoreAndKeepsTheCopy(string? reportedHash)
    {
        _provision = (usb, _, _) =>
        {
            StickWasErased();
            return new CreatorActionService.CreateUsbResult(
                true, usb.RootPath, new CreatorTransaction(CreatorStep.Complete), RestoredStorageSha256: reportedHash);
        };

        var (result, _) = await RunAsync();

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(UsbProvisionerClient.StorageRestoreFailedKey);
        result.BackupKept.Should().BeTrue();
        BackupFolders().Should().ContainSingle();
    }

    [Fact]
    public async Task ARestoreThatDidNotVerifyKeepsTheCopy()
    {
        _provision = (usb, _, _) =>
        {
            StickWasErased();
            return Failed(usb, "launcher.create.error.safety.possibly_modified", UsbProvisionerClient.StorageRestoreFailedKey);
        };

        var (result, _) = await RunAsync();

        result.ErrorMessageKey.Should().Be(UsbProvisionerClient.StorageRestoreFailedKey);
        result.BackupKept.Should().BeTrue();
        Update().FindPending().Should().ContainSingle();
    }

    [Fact]
    public async Task WhenTheProvisionerNeverTouchedTheStickTheCopyDoesNotStayBehindToGrowStale()
    {
        // The Windows prompt was declined: the storage on the stick is still the current one.
        _provision = (usb, _, _) => Failed(usb, StorageKeepingUpdate.UnchangedSafetyKey, "launcher.create.error.provisioning");

        var (result, _) = await RunAsync();

        result.Success.Should().BeFalse();
        result.UsbChanged.Should().BeFalse();
        result.BackupKept.Should().BeFalse();
        BackupFolders().Should().BeEmpty();
        Update().FindPending().Should().BeEmpty();
    }

    [Fact]
    public async Task ASafetyNoteAloneIsNotEvidenceThatTheStickIsUnchanged()
    {
        // "Unchanged" in the text, but no statement from the provisioner behind it - and the
        // stick no longer shows that it is the one the copy was made from.
        _provision = (usb, _, _) =>
        {
            StickWasErased();
            return Failed(usb, StorageKeepingUpdate.UnchangedSafetyKey) with { UsbProvenUnchanged = false };
        };

        var (result, _) = await RunAsync();

        result.BackupKept.Should().BeTrue();
        result.UsbChanged.Should().BeTrue();
        BackupFolders().Should().ContainSingle();
    }

    [Theory]
    [InlineData("launcher.create.error.safety.unknown")]
    [InlineData("launcher.create.error.safety.possibly_modified")]
    public async Task AFailureOfUnknownKindOnAStickThatWasNeverErasedDoesNotLeaveAStaleCopy(string safetyKey)
    {
        // The provisioner vanished without a result, or the launcher's own code failed before
        // it ran: nothing says "unchanged", but the stick still carries the provisioning id it
        // had when the copy was made.
        _provision = (usb, _, _) => Failed(usb, safetyKey);

        var (result, _) = await RunAsync();

        result.Success.Should().BeFalse();
        result.BackupKept.Should().BeFalse("the stick itself proves the copy redundant");
        result.UsbChanged.Should().BeFalse();
        result.StorageOnDrive.Should().BeFalse();
        BackupFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task AFailureAfterTheStickWasMarkedReadyDropsTheCopyBecauseTheProvisionerReportedTheRestoredHash()
    {
        // Restored, read back, marked ready - and then no drive letter.
        _provision = (usb, _, keep) =>
        {
            StickWasErased();
            return Failed(usb, "launcher.create.error.safety.possibly_modified", "launcher.create.error.provisioning") with
            {
                RestoredStorageSha256 = StorageBackupStore.ReadManifest(keep.BackupManifestPath!).Sha256
            };
        };

        var (result, _) = await RunAsync();

        result.Success.Should().BeFalse();
        result.StorageOnDrive.Should().BeTrue();
        result.BackupKept.Should().BeFalse();
        BackupFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task AStickThatNamesTheCopyAfterALostResultDropsTheCopy()
    {
        // The result never arrived, but the stick is ready and its metadata names this copy.
        _provision = (usb, _, keep) =>
        {
            var manifest = StorageBackupStore.ReadManifest(keep.BackupManifestPath!);
            _installed = _installed with
            {
                RequestId = Guid.NewGuid().ToString(), VerifiedUtc = "2026-11-27T12:00:00+00:00",
                RestoredFromBackupId = manifest.Id, RestoredStorageSha256 = manifest.Sha256
            };
            throw new IOException("the pipe broke");
        };

        var (result, _) = await RunAsync();

        result.StorageOnDrive.Should().BeTrue();
        result.BackupKept.Should().BeFalse();
        BackupFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task TheProvisionerIsGivenTheHashOfTheManifestThatWasVerifiedNotOfTheFileOnDisk()
    {
        UsbStorageKeep? kept = null;
        string? verifiedBytesHash = null;
        _backupOptions = new StorageBackupOptions { FreeSpace = _ => long.MaxValue, MinimumFreeBytes = 0 };
        _provision = (usb, image, keep) =>
        {
            kept = keep;
            verifiedBytesHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(keep.BackupManifestPath!)));
            return RestoreFaithfully(usb, image, keep);
        };

        await RunAsync();

        kept!.BackupManifestSha256.Should().Be(verifiedBytesHash);
    }

    private static StorageBackupManifest Copy(string id, string sha256, StorageBackupSource? source) => new(
        StorageBackupStore.CurrentSchema, id, StorageBackupStore.StateVerified, StorageSize, 1024 * 1024, 1024 * 1024, sha256,
        [new StorageBackupExtent(0, 1024 * 1024)], new StorageBackupDevice("U", "S", DiskSize), null, null, DateTimeOffset.UtcNow, Source: source);

    [Theory]
    // state, stick requestId, stick verifiedUtc, restoredFrom id, restoredFrom sha, expected
    [InlineData("ready", "other", null, "copy", "hash", StorageCopyRedundancy.RestoredToStick)]
    [InlineData("ready", "other", null, "COPY", "HASH", StorageCopyRedundancy.RestoredToStick)]
    [InlineData("ready", "other", null, "copy", "another-hash", StorageCopyRedundancy.None)]
    [InlineData("ready", "other", null, "another-copy", "hash", StorageCopyRedundancy.None)]
    [InlineData("verifying", "other", null, "copy", "hash", StorageCopyRedundancy.None)]
    [InlineData("ready", "request", "then", null, null, StorageCopyRedundancy.StickNeverErased)]
    [InlineData("ready", "REQUEST", "then", null, null, StorageCopyRedundancy.StickNeverErased)]
    [InlineData("ready", "request", null, null, null, StorageCopyRedundancy.StickNeverErased)]
    [InlineData("ready", "request", "later", null, null, StorageCopyRedundancy.None)]
    [InlineData("verifying", "request", "then", null, null, StorageCopyRedundancy.None)]
    [InlineData("ready", "other", "then", null, null, StorageCopyRedundancy.None)]
    [InlineData("ready", null, "then", null, null, StorageCopyRedundancy.None)]
    [InlineData(null, "request", "then", null, null, StorageCopyRedundancy.None)]
    public void OnlyAReadyStickThatNamesTheCopyOrWasNeverErasedMakesACopyRedundant(
        string? state, string? requestId, string? verifiedUtc, string? restoredId, string? restoredSha, StorageCopyRedundancy expected)
    {
        var copy = Copy("copy", "hash", new StorageBackupSource("request", "then"));
        var stick = new InstalledOsImage(null, null, null, 0, state, requestId, verifiedUtc, restoredId, restoredSha);

        StorageKeepingUpdate.Redundancy(copy, stick).Should().Be(expected);
    }

    [Fact]
    public void ACopyMadeFromAStickWithoutAProvisioningIdIsNeverCalledRedundantByThatRule()
    {
        var stick = new InstalledOsImage(null, null, null, 0, "ready", null, null);

        StorageKeepingUpdate.Redundancy(Copy("copy", "hash", null), stick).Should().Be(StorageCopyRedundancy.None);
        StorageKeepingUpdate.Redundancy(Copy("copy", "hash", new StorageBackupSource(null, null)), stick).Should().Be(StorageCopyRedundancy.None);
        StorageKeepingUpdate.Redundancy(Copy("copy", "hash", new StorageBackupSource("", "then")), stick with { RequestId = "" }).Should().Be(StorageCopyRedundancy.None);
        StorageKeepingUpdate.Redundancy(Copy("copy", "hash", new StorageBackupSource("request", "then")), null).Should().Be(StorageCopyRedundancy.None);
    }

    [Fact]
    public async Task LookingAtAReadyStickRemovesExactlyTheCopiesItProvesRedundant()
    {
        var pending = await LeavePendingBackupAsync();

        // A different stick: nothing is removed.
        Update().ReconcileWithStick(_usbRoot).Should().BeEmpty();
        Update().FindPending().Should().ContainSingle();
        Update().HoldsStorage(_usbRoot).Should().BeFalse("it is not ready");

        // The stick the copy was made from, ready and never erased.
        _installed = _installed with { State = "ready", RequestId = StickRequestId, VerifiedUtc = StickVerifiedUtc };
        Update().HoldsStorage(_usbRoot).Should().BeTrue();
        Update().ReconcileWithStick(_usbRoot).Should().ContainSingle().Which.Reason.Should().Be(StorageCopyRedundancy.StickNeverErased);
        Update().FindPending().Should().BeEmpty();
        Directory.Exists(pending.Directory).Should().BeFalse();
    }

    [Fact]
    public async Task AnOutcomeThatIsNotKnownKeepsTheCopy()
    {
        _provision = (_, _, _) =>
        {
            StickWasErased();
            throw new InvalidOperationException("the pipe broke");
        };

        var (result, _) = await RunAsync();

        result.Success.Should().BeFalse();
        result.UsbChanged.Should().BeTrue();
        result.BackupKept.Should().BeTrue();
        BackupFolders().Should().ContainSingle();
    }

    [Fact]
    public async Task AStorageThatWasNeverCreatedIsNotCopiedAndKeepsItsSize()
    {
        _storage = SparseImage.Zeros(StorageSize);
        UsbStorageKeep? kept = null;
        _provision = (usb, image, keep) =>
        {
            kept = keep;
            BackupFolders().Should().BeEmpty();
            return RestoreFaithfully(usb, image, keep);
        };

        var (result, _) = await RunAsync();

        result.Success.Should().BeTrue();
        kept.Should().Be(new UsbStorageKeep(StorageSize, null));
        BackupFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task ACopyThatDoesNotVerifyNeverLeadsToAnErase()
    {
        _backupOptions = new StorageBackupOptions
        {
            FreeSpace = _ => long.MaxValue,
            MinimumFreeBytes = 0,
            BeforeVerify = directory =>
            {
                var blocks = Path.Combine(directory, StorageBackupStore.BlocksFileName);
                var bytes = File.ReadAllBytes(blocks);
                bytes[7] ^= 0x10;
                File.WriteAllBytes(blocks, bytes);
            }
        };

        var (result, _) = await RunAsync();

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(StorageKeepingUpdate.BackupFailedKey);
        result.UsbChanged.Should().BeFalse();
        _events.Should().NotContain("provision");
        BackupFolders().Should().BeEmpty();
        _sessionHeld.Should().BeFalse();
    }

    [Fact]
    public async Task TooLittleRoomOnThePcStopsBeforeAnythingIsErased()
    {
        _backupOptions = new StorageBackupOptions { FreeSpace = _ => 1024, MinimumFreeBytes = 0 };

        var (result, _) = await RunAsync();

        result.ErrorMessageKey.Should().Be(StorageKeepingUpdate.NoSpaceKey);
        result.UsbChanged.Should().BeFalse();
        _events.Should().NotContain("provision");
        BackupFolders().Should().BeEmpty();
    }

    [Fact]
    public async Task ARunningVmOwnsTheStickAndTheUpdateDoesNotStart()
    {
        _sessionHeldElsewhere = true;

        var (result, _) = await RunAsync();

        result.ErrorMessageKey.Should().Be(StorageKeepingUpdate.SessionRunningKey);
        result.UsbChanged.Should().BeFalse();
        _events.Should().BeEmpty("the storage is not even opened");
    }

    [Fact]
    public async Task AStorageThatCannotBeOpenedExclusivelyStopsTheUpdate()
    {
        _storage = SparseImage.Unopenable();

        var (result, _) = await RunAsync();

        result.ErrorMessageKey.Should().Be(StorageKeepingUpdate.StorageBusyKey);
        _events.Should().NotContain("provision");
        _sessionHeld.Should().BeFalse();
    }

    [Fact]
    public async Task TheStickMustBeFoundAgainAsOnePhysicalDrive()
    {
        var other = new UsbDriveSnapshot(Path.Combine(_temp, "other"), "DATA", "NTFS", DiskSize, 0, true, true, Identity with { UniqueId = "OTHER" });
        foreach (var drives in new IReadOnlyList<UsbDriveSnapshot>[]
                 {
                     [],
                     [other],
                     [_drives[0], _drives[0] with { PhysicalIdentity = Identity with { DiskNumber = 9 } }],
                     [_drives[0] with { PhysicalIdentity = null }],
                     [_drives[0] with { PhysicalIdentity = Identity with { IsReadOnly = true } }],
                     [_drives[0] with { PhysicalIdentity = Identity with { UniqueId = " " } }]
                 })
        {
            _drives = drives;

            var (result, _) = await RunAsync();

            result.ErrorMessageKey.Should().Be(StorageKeepingUpdate.DriveNotIdentifiedKey);
            result.UsbChanged.Should().BeFalse();
        }

        _events.Should().BeEmpty();
    }

    [Fact]
    public async Task AStorageThatDoesNotFitBesideTheNewImageIsRefusedBeforeAnythingIsCopied()
    {
        var small = 2 * (2 * Gigabyte) + StorageSize; // no room left for metadata and layout
        _drives = [_drives[0] with { TotalSizeBytes = small, PhysicalIdentity = Identity with { CapacityBytes = small } }];

        var (result, _) = await RunAsync();

        result.ErrorMessageKey.Should().Be(UsbProvisionerClient.StorageDoesNotFitKey);
        result.UsbChanged.Should().BeFalse();
        _events.Should().BeEmpty();
    }

    [Fact]
    public async Task CancellingWhileTheStorageIsSavedLeavesEverythingAsItWas()
    {
        using var cancellation = new CancellationTokenSource();
        _backupOptions = new StorageBackupOptions { FreeSpace = _ => { cancellation.Cancel(); return long.MaxValue; }, MinimumFreeBytes = 0 };

        var (result, _) = await RunAsync(cancellation.Token);

        result.Cancelled.Should().BeTrue();
        result.UsbChanged.Should().BeFalse();
        _events.Should().NotContain("provision");
        BackupFolders().Should().BeEmpty();
    }

    private async Task<PendingStorageBackup> LeavePendingBackupAsync()
    {
        _provision = (usb, _, _) =>
        {
            StickWasErased();
            return Failed(usb, "launcher.create.error.safety.possibly_modified");
        };
        await RunAsync();
        _provision = null;
        _events.Clear();
        _recovering = true;
        return Update().FindPending()[0];
    }

    [Fact]
    public async Task ASavedStorageIsRestoredToAChosenDriveAndThenDeleted()
    {
        var pending = await LeavePendingBackupAsync();
        UsbStorageKeep? kept = null;
        var verifiedManifestHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(pending.ManifestPath)));
        _provision = (usb, image, keep) =>
        {
            kept = keep;
            return RestoreFaithfully(usb, image, keep);
        };

        var result = await Update().RestoreAsync(_drives[0], Image, pending, new Inline<CreatorActionService.CreatorStepProgress>(_ => { }));

        result.Success.Should().BeTrue();
        kept!.DataImageSizeBytes.Should().Be(StorageSize);
        kept.BackupManifestPath.Should().Be(pending.ManifestPath);
        kept.BackupManifestSha256.Should().Be(verifiedManifestHash);
        BackupFolders().Should().BeEmpty();
        Update().FindPending().Should().BeEmpty();
    }

    [Fact]
    public async Task ARecoveryThatFailsNeverDeletesTheCopyNotEvenWhenNothingWasWritten()
    {
        var pending = await LeavePendingBackupAsync();
        foreach (var safety in new[] { StorageKeepingUpdate.UnchangedSafetyKey, "launcher.create.error.safety.possibly_modified", "launcher.create.error.safety.unknown" })
        {
            _provision = (usb, _, _) => Failed(usb, safety);

            var result = await Update().RestoreAsync(_drives[0], Image, pending, new Inline<CreatorActionService.CreatorStepProgress>(_ => { }));

            result.Success.Should().BeFalse();
            Update().FindPending().Should().ContainSingle(safety);
        }

        _provision = (usb, _, _) => new CreatorActionService.CreateUsbResult(true, usb.RootPath, new CreatorTransaction(CreatorStep.Complete));
        var unconfirmed = await Update().RestoreAsync(_drives[0], Image, pending, new Inline<CreatorActionService.CreatorStepProgress>(_ => { }));
        unconfirmed.Success.Should().BeFalse();
        unconfirmed.ErrorMessageKey.Should().Be(UsbProvisionerClient.StorageRestoreFailedKey);
        Update().FindPending().Should().ContainSingle();
    }

    [Fact]
    public async Task ADamagedSavedStorageIsRefusedBeforeTheDriveIsErased()
    {
        var pending = await LeavePendingBackupAsync();
        var blocks = Path.Combine(pending.Directory, StorageBackupStore.BlocksFileName);
        var bytes = File.ReadAllBytes(blocks);
        bytes[0] ^= 0x01;
        File.WriteAllBytes(blocks, bytes);

        var result = await Update().RestoreAsync(_drives[0], Image, pending, new Inline<CreatorActionService.CreatorStepProgress>(_ => { }));

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be(UsbProvisionerClient.StorageBackupInvalidKey);
        result.ErrorSafetyMessageKey.Should().Be(StorageKeepingUpdate.UnchangedSafetyKey);
        _events.Should().NotContain("provision");
        File.Exists(pending.ManifestPath).Should().BeTrue("nothing deletes it automatically");
    }

    [Fact]
    public async Task ASavedStorageIsNotRestoredToADriveItDoesNotFitOn()
    {
        var pending = await LeavePendingBackupAsync();
        var small = _drives[0] with { PhysicalIdentity = Identity with { CapacityBytes = 4 * Gigabyte } };

        var result = await Update().RestoreAsync(small, Image, pending, new Inline<CreatorActionService.CreatorStepProgress>(_ => { }));

        result.ErrorMessageKey.Should().Be(UsbProvisionerClient.StorageDoesNotFitKey);
        _events.Should().NotContain("provision");
        Update().FindPending().Should().ContainSingle();
    }

    /// <summary>Every kind of result the provisioner can send, and whether it authorises dropping a saved storage.</summary>
    public static TheoryData<UsbProvisioningStatus, bool, string?, bool> ProvisionerResults()
    {
        var data = new TheoryData<UsbProvisioningStatus, bool, string?, bool>();
        foreach (var status in Enum.GetValues<UsbProvisioningStatus>())
        {
            foreach (var saysUnchanged in new[] { false, true })
            {
                foreach (var restoredHash in new[] { null, new string('d', 64) })
                {
                    // Only its own statement, on a result that stopped before the disk change.
                    var proven = saysUnchanged && status is UsbProvisioningStatus.Rejected or UsbProvisioningStatus.FailedBeforeDiskChange && saysUnchanged;
                    data.Add(status, saysUnchanged, restoredHash, proven);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ProvisionerResults))]
    public void OnlyTheProvisionersOwnStatementBeforeTheDiskChangeCountsAsUnchanged(
        UsbProvisioningStatus status, bool saysUnchanged, string? restoredHash, bool expected)
    {
        var result = new UsbProvisioningResult(Guid.NewGuid(), status, "message", RestoredStorageSha256: restoredHash, DiskUnchanged: saysUnchanged);

        UsbProvisionerClient.ProvenUnchanged(result).Should().Be(expected);
        var failure = UsbProvisionerClient.BuildProvisioningFailure(result, @"E:\", CreatorActionService.CreateTransaction());
        failure.UsbProvenUnchanged.Should().Be(expected);
        (failure.ErrorSafetyMessageKey == StorageKeepingUpdate.UnchangedSafetyKey).Should().Be(expected, "the page says 'unchanged' only where it is proven");
        failure.RestoredStorageSha256.Should().Be(restoredHash, "a hash reported with a failure is passed on: the stick was marked ready before the failure");
    }

    [Fact]
    public void EveryFailureKindAndAMissingResultLeaveTheQuestionOpen()
    {
        UsbProvisionerClient.ProvenUnchanged(null).Should().BeFalse();
        UsbProvisionerClient.BuildProvisioningFailure(null, @"E:\", CreatorActionService.CreateTransaction()).UsbProvenUnchanged.Should().BeFalse();
        foreach (var kind in Enum.GetValues<UsbProvisioningFailure>())
        {
            // The kind of fault never decides it - not "rejected", not "backup invalid", nothing.
            var rejected = new UsbProvisioningResult(Guid.NewGuid(), UsbProvisioningStatus.Rejected, "message", Failure: kind);
            UsbProvisionerClient.BuildProvisioningFailure(rejected, @"E:\", CreatorActionService.CreateTransaction())
                .UsbProvenUnchanged.Should().BeFalse(kind.ToString());
            var interrupted = new UsbProvisioningResult(Guid.NewGuid(), UsbProvisioningStatus.InterruptedAfterDiskChange, "message", Failure: kind, DiskUnchanged: true);
            UsbProvisionerClient.BuildProvisioningFailure(interrupted, @"E:\", CreatorActionService.CreateTransaction())
                .UsbProvenUnchanged.Should().BeFalse(kind.ToString());
        }
    }

    [Fact]
    public void TheCleanupAtStartNeverLooksInsideTheBackupFolder()
    {
        var root = Path.Combine(_temp, "DexTor");
        var backup = Path.Combine(DexTorStorage.StorageBackupUnder(root), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        foreach (var name in new[] { "manifest.json", "blocks.bin", "blocks.bin.tmp", "manifest.json.partial" })
        {
            File.WriteAllText(Path.Combine(backup, name), "kept");
            File.SetLastWriteTimeUtc(Path.Combine(backup, name), DateTime.UtcNow.AddYears(-2));
        }

        Directory.SetLastWriteTimeUtc(backup, DateTime.UtcNow.AddYears(-2));

        TemporaryCacheCleaner.Clean(root, DateTime.UtcNow);

        Directory.GetFiles(backup).Should().HaveCount(4);
    }

    private sealed class Inline<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>A storage image of gigabytes that holds data in a few places and zeros elsewhere, without a file.</summary>
    internal sealed class SparseImage
    {
        private readonly long _length;
        private readonly (long Offset, byte[] Data)[] _runs;
        private readonly bool _unopenable;

        private SparseImage(long length, (long, byte[])[] runs, bool unopenable = false)
        {
            _length = length;
            _runs = runs;
            _unopenable = unopenable;
        }

        internal static SparseImage Zeros(long length) => new(length, []);

        internal static SparseImage Unopenable() => new(0, [], unopenable: true);

        internal static SparseImage WithData(long length)
        {
            static byte[] Run(int count, int seed)
            {
                var data = new byte[count];
                new Random(seed).NextBytes(data);
                data[0] |= 1;
                data[^1] |= 1;
                return data;
            }

            return new SparseImage(length,
            [
                (0, Run(4096, 1)),                      // the LUKS header, at the very start
                (length / 2 + 12345, Run(3_000_000, 2)), // somewhere in the middle, across blocks
                (length - 700, Run(700, 3))             // the very end
            ]);
        }

        internal Stream Open(Action closed) => _unopenable
            ? throw new IOException("The process cannot access the file because it is being used by another process.")
            : new View(this, closed);

        private sealed class View(SparseImage image, Action closed) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => image._length;
            public override long Position { get; set; }

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                var count = (int)Math.Min(buffer.Length, image._length - Position);
                if (count <= 0) return 0;
                var target = buffer[..count];
                target.Clear();
                foreach (var (runOffset, data) in image._runs)
                {
                    var from = Math.Max(runOffset, Position);
                    var to = Math.Min(runOffset + data.Length, Position + count);
                    if (from < to) data.AsSpan((int)(from - runOffset), (int)(to - from)).CopyTo(target[(int)(from - Position)..]);
                }

                Position += count;
                return count;
            }

            public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                _ => image._length + offset
            };

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) closed();
                base.Dispose(disposing);
            }
        }
    }
}
