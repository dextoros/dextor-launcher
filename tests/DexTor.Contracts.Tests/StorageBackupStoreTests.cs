using System.Security.Cryptography;
using DexTor.Contracts;
using FluentAssertions;
using Xunit;

namespace DexTor.Contracts.Tests;

/// <summary>
/// The copy of Secure Storage an OS update keeps on the PC: what is read from the stick is what
/// comes back, byte for byte, and a damaged copy is never called verified.
/// </summary>
public sealed class StorageBackupStoreTests : IDisposable
{
    private const int Block = 4096;
    private static readonly StorageBackupDevice Device = new("USB-UNIQUE", "SERIAL-1", 32L * 1024 * 1024 * 1024);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-backup-tests-" + Guid.NewGuid().ToString("N"));

    public StorageBackupStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string BackupRoot => Path.Combine(_root, "storage-backup");

    private static StorageBackupOptions Options(Action<string>? beforeVerify = null, Func<string, long>? freeSpace = null) => new()
    {
        BlockSizeBytes = Block,
        FreeSpace = freeSpace ?? (_ => long.MaxValue),
        MinimumFreeBytes = 0,
        BeforeVerify = beforeVerify
    };

    private static byte[] Image(int length, params (int Offset, int Length)[] randomRuns)
    {
        var image = new byte[length];
        foreach (var (offset, count) in randomRuns)
        {
            RandomNumberGenerator.Fill(image.AsSpan(offset, count));
            // A run that happened to start or end with a zero byte would still be a run.
            image[offset] |= 1;
            image[offset + count - 1] |= 1;
        }

        return image;
    }

    private byte[] RoundTrip(byte[] image, out StorageBackupResult result)
    {
        using (var source = new MemoryStream(image, writable: false))
        {
            result = StorageBackupStore.Create(source, BackupRoot, Device, options: Options());
        }

        result.Skipped.Should().BeFalse();
        var manifest = StorageBackupStore.VerifyBackup(Path.GetDirectoryName(result.ManifestPath!)!);
        var target = new byte[manifest.LogicalSizeBytes];
        using (var blocks = File.OpenRead(Path.Combine(Path.GetDirectoryName(result.ManifestPath!)!, StorageBackupStore.BlocksFileName)))
        using (var stream = new MemoryStream(target, writable: true))
        {
            StorageBackupStore.Restore(manifest, blocks, stream);
        }

        return target;
    }

    /// <summary>Shape, image length, then offset and length of each run of data.</summary>
    public static TheoryData<string, int, int[]> Shapes => new()
    {
        { "data at the very start", Block * 16, [0, 100] },
        { "data in the middle", Block * 16, [Block * 7 + 13, Block * 2] },
        { "data in the last partial block", Block * 16 + 777, [Block * 16 + 700, 77] },
        { "size not a multiple of the block", Block * 5 + 1, [1, 10, Block * 5, 1] },
        { "start, middle and end", Block * 32 + 100, [0, 5, Block * 10, Block * 3 + 5, Block * 32, 100] },
        { "fully non-zero", Block * 9 + 321, [0, Block * 9 + 321] },
        { "smaller than one block", 1000, [10, 20] }
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void WhatIsReadFromTheStickComesBackByteForByte(string shape, int length, int[] runs)
    {
        var image = Image(length, runs.Chunk(2).Select(run => (run[0], run[1])).ToArray());

        var restored = RoundTrip(image, out var result);

        restored.AsSpan().SequenceEqual(image).Should().BeTrue(shape);
        result.Manifest!.State.Should().Be(StorageBackupStore.StateVerified);
        result.Manifest.LogicalSizeBytes.Should().Be(length);
        result.Manifest.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(image)));
        result.Manifest.StoredBytes.Should().BeLessThanOrEqualTo(length);
    }

    [Fact]
    public void OnlyBlocksThatHoldDataAreStored()
    {
        var image = Image(Block * 64, (Block * 3, 10), (Block * 40, Block));

        RoundTrip(image, out var result);

        result.Manifest!.StoredBytes.Should().Be(Block * 2);
        result.Manifest.Extents.Should().Equal(new StorageBackupExtent(Block * 3, Block), new StorageBackupExtent(Block * 40, Block));
    }

    [Fact]
    public void AnImageOfZerosIsSkippedAndLeavesNothingBehind()
    {
        using var source = new MemoryStream(new byte[Block * 8 + 5]);

        var result = StorageBackupStore.Create(source, BackupRoot, Device, options: Options());

        result.Skipped.Should().BeTrue();
        result.ManifestPath.Should().BeNull();
        result.LogicalSizeBytes.Should().Be(Block * 8 + 5);
        Directory.GetDirectories(BackupRoot).Should().BeEmpty();
        StorageBackupStore.FindPending(BackupRoot).Should().BeEmpty();
    }

    [Fact]
    public void ACopyDamagedBeforeItIsReadBackIsNotVerifiedAndIsRemoved()
    {
        var image = Image(Block * 8, (Block, Block * 2));
        using var source = new MemoryStream(image);

        var act = () => StorageBackupStore.Create(source, BackupRoot, Device, options: Options(beforeVerify: directory =>
        {
            var blocks = Path.Combine(directory, StorageBackupStore.BlocksFileName);
            var bytes = File.ReadAllBytes(blocks);
            bytes[100] ^= 0x01;
            File.WriteAllBytes(blocks, bytes);
        }));

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.VerificationFailed);
        Directory.GetDirectories(BackupRoot).Should().BeEmpty();
        StorageBackupStore.FindPending(BackupRoot).Should().BeEmpty();
    }

    [Fact]
    public void AFlippedByteInAVerifiedCopyIsDetected()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var directory = Path.GetDirectoryName(result.ManifestPath!)!;
        var blocks = Path.Combine(directory, StorageBackupStore.BlocksFileName);
        var bytes = File.ReadAllBytes(blocks);
        bytes[^1] ^= 0x80;
        File.WriteAllBytes(blocks, bytes);

        var act = () => StorageBackupStore.VerifyBackup(directory);

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.VerificationFailed);
    }

    [Fact]
    public void ATruncatedCopyIsDetected()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var directory = Path.GetDirectoryName(result.ManifestPath!)!;
        using (var blocks = new FileStream(Path.Combine(directory, StorageBackupStore.BlocksFileName), FileMode.Open, FileAccess.Write))
        {
            blocks.SetLength(blocks.Length - 1);
        }

        var act = () => StorageBackupStore.VerifyBackup(directory);

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.VerificationFailed);
    }

    [Theory]
    [InlineData("\"logicalSizeBytes\":32768", "\"logicalSizeBytes\":36864")]
    [InlineData("\"offset\":4096", "\"offset\":8192")]
    [InlineData("\"offset\":4096", "\"offset\":4097")]
    [InlineData("\"storedBytes\":8192", "\"storedBytes\":4096")]
    [InlineData("\"schema\":1", "\"schema\":2")]
    public void ATamperedManifestIsDetected(string original, string replacement)
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var json = File.ReadAllText(result.ManifestPath!);
        json.Should().Contain(original);
        File.WriteAllText(result.ManifestPath!, json.Replace(original, replacement));

        var act = () => StorageBackupStore.VerifyBackup(Path.GetDirectoryName(result.ManifestPath!)!);

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.VerificationFailed);
    }

    [Fact]
    public void AManifestWithAnotherHashIsDetected()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var manifest = StorageBackupStore.ReadManifest(result.ManifestPath!);
        File.WriteAllText(result.ManifestPath!, File.ReadAllText(result.ManifestPath!).Replace(manifest.Sha256, new string('a', 64)));

        var act = () => StorageBackupStore.VerifyBackup(Path.GetDirectoryName(result.ManifestPath!)!);

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.VerificationFailed);
    }

    [Fact]
    public void ACopyThatWasNeverCompletedIsNotAVerifiedOne()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        StorageBackupStore.MarkState(result.ManifestPath!, StorageBackupStore.StateCopying);

        var act = () => StorageBackupStore.VerifyBackup(Path.GetDirectoryName(result.ManifestPath!)!);

        act.Should().Throw<StorageBackupException>();
        StorageBackupStore.FindPending(BackupRoot).Should().BeEmpty();
    }

    [Fact]
    public void RunningOutOfSpaceAbortsCleanlyAndOnlyReadsTheSource()
    {
        var image = Image(Block * 64, (0, Block * 64));
        var before = (byte[])image.Clone();
        var calls = 0;
        using var source = new MemoryStream(image, writable: false);

        var act = () => StorageBackupStore.Create(source, BackupRoot, Device,
            options: Options(freeSpace: _ => ++calls > 2 ? 0 : long.MaxValue));

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.InsufficientSpace);
        image.AsSpan().SequenceEqual(before).Should().BeTrue();
        Directory.GetDirectories(BackupRoot).Should().BeEmpty();
    }

    [Fact]
    public void NoSpaceAtAllIsRefusedBeforeAnythingIsCopied()
    {
        using var source = new MemoryStream(Image(Block * 4, (0, 10)), writable: false);

        var act = () => StorageBackupStore.Create(source, BackupRoot, Device, options: Options(freeSpace: _ => 0));

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.InsufficientSpace);
        source.Position.Should().Be(0);
    }

    [Fact]
    public void CancellingRemovesTheUnfinishedCopy()
    {
        using var source = new MemoryStream(Image(Block * 64, (0, Block * 64)), writable: false);
        using var cancellation = new CancellationTokenSource();

        var act = () => StorageBackupStore.Create(source, BackupRoot, Device, options: Options(),
            progress: (done, _) => { if (done >= Block * 8) cancellation.Cancel(); },
            cancellationToken: cancellation.Token);

        act.Should().Throw<OperationCanceledException>();
        Directory.GetDirectories(BackupRoot).Should().BeEmpty();
    }

    [Fact]
    public void RestoreRefusesATargetOfAnotherSizeAndNeverResizesIt()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var directory = Path.GetDirectoryName(result.ManifestPath!)!;
        using var blocks = File.OpenRead(Path.Combine(directory, StorageBackupStore.BlocksFileName));
        using var target = new MemoryStream(new byte[Block * 9]);

        var act = () => StorageBackupStore.Restore(result.Manifest!, blocks, target);

        act.Should().Throw<StorageBackupException>();
        target.Length.Should().Be(Block * 9);
        target.ToArray().Should().OnlyContain(value => value == 0);
    }

    [Fact]
    public void AVerifiedCopyIsPendingUntilItIsMarkedRestored()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);

        StorageBackupStore.FindPending(BackupRoot).Should().ContainSingle()
            .Which.ManifestPath.Should().Be(result.ManifestPath);
        // A pass that tidies up never takes a verified copy.
        StorageBackupStore.RemoveFinishedAndUnfinished(BackupRoot);
        File.Exists(result.ManifestPath!).Should().BeTrue();

        StorageBackupStore.MarkState(result.ManifestPath!, StorageBackupStore.StateRestored);
        StorageBackupStore.FindPending(BackupRoot).Should().BeEmpty();
        StorageBackupStore.RemoveFinishedAndUnfinished(BackupRoot);
        Directory.Exists(Path.GetDirectoryName(result.ManifestPath!)!).Should().BeFalse();
    }

    [Fact]
    public void TheManifestRecordsTheStickAndTheImages()
    {
        using var source = new MemoryStream(Image(Block * 4, (0, 10)), writable: false);

        var result = StorageBackupStore.Create(source, BackupRoot, Device,
            new StorageBackupImage("DextorOS_1_1_50.iso", "1.1.50", new string('b', 64)),
            new StorageBackupImage(null, "1.1.49", new string('c', 64)),
            Options());

        var manifest = StorageBackupStore.ReadManifest(result.ManifestPath!);
        manifest.Device.Should().Be(Device);
        manifest.NewImage!.Version.Should().Be("1.1.50");
        manifest.PreviousImage!.Version.Should().Be("1.1.49");
        manifest.BlockSizeBytes.Should().Be(Block);
        Directory.GetFiles(Path.GetDirectoryName(result.ManifestPath!)!).Select(Path.GetFileName)
            .Should().BeEquivalentTo(StorageBackupStore.ManifestFileName, StorageBackupStore.BlocksFileName);
    }

    [Theory]
    [InlineData(@"{root}\..\elsewhere\0123456789abcdef0123456789abcdef\manifest.json")]
    [InlineData(@"{root}\0123456789abcdef0123456789abcdef\..\0123456789abcdef0123456789abcdef\manifest.json")]
    [InlineData(@"{root}\0123456789abcdef0123456789abcdef\other.json")]
    [InlineData(@"{root}\not-an-id\manifest.json")]
    [InlineData(@"{root}\0123456789abcdef0123456789abcdef\deeper\manifest.json")]
    [InlineData(@"{root}\manifest.json")]
    [InlineData(@"{parent}\manifest.json")]
    [InlineData(@"\\server\share\storage-backup\0123456789abcdef0123456789abcdef\manifest.json")]
    [InlineData(@"storage-backup\0123456789abcdef0123456789abcdef\manifest.json")]
    [InlineData("")]
    public void AManifestPathOutsideTheBackupFolderIsRefused(string template)
    {
        var path = template.Replace("{root}", BackupRoot).Replace("{parent}", _root);

        var act = () => StorageBackupStore.RequireInsideRoot(BackupRoot, path);

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.InvalidLocation);
    }

    [Fact]
    public void AManifestPathInsideTheBackupFolderGivesItsId()
    {
        const string id = "0123456789abcdef0123456789abcdef";

        StorageBackupStore.RequireInsideRoot(BackupRoot, Path.Combine(BackupRoot, id, "manifest.json")).Should().Be(id);
    }

    [Fact]
    public void BackupFilesAreOpenedOnlyAsOrdinaryFilesOfTheirOwnFolder()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var id = result.Manifest!.Id;

        using (var blocks = StorageBackupStore.OpenGuarded(BackupRoot, id, StorageBackupStore.BlocksFileName))
        {
            blocks.Length.Should().Be(result.Manifest.StoredBytes);
            // Held without write or delete sharing: it stays the file that was checked.
            var replace = () => File.WriteAllBytes(Path.Combine(BackupRoot, id, StorageBackupStore.BlocksFileName), [1]);
            replace.Should().Throw<IOException>();
        }

        var other = () => StorageBackupStore.OpenGuarded(BackupRoot, id, "request.json");
        other.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.InvalidLocation);
        var missing = () => StorageBackupStore.OpenGuarded(BackupRoot, new string('f', 32), StorageBackupStore.BlocksFileName);
        missing.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.InvalidLocation);
    }

    [Fact]
    public void AJunctionInPlaceOfTheBackupFolderIsRefused()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var id = result.Manifest!.Id;
        var real = Path.Combine(_root, "moved");
        Directory.Move(Path.Combine(BackupRoot, id), real);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(BackupRoot, id), real);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Creating a link needs a privilege this account may not have; nothing to test then.
            return;
        }

        var act = () => StorageBackupStore.OpenGuarded(BackupRoot, id, StorageBackupStore.BlocksFileName);

        act.Should().Throw<StorageBackupException>().Which.Failure.Should().Be(StorageBackupFailure.InvalidLocation);
    }

    [Fact]
    public void TheManifestRecordsWhatTheStickSaidAndItsOwnHashIsTheHashOfTheVerifiedBytes()
    {
        using var source = new MemoryStream(Image(Block * 4, (0, 10)), writable: false);
        var options = new StorageBackupOptions
        {
            BlockSizeBytes = Block, FreeSpace = _ => long.MaxValue, MinimumFreeBytes = 0,
            Stick = new StorageBackupSource("5b0c7d0e-1111-2222-3333-444455556666", "2026-11-01T10:00:00+00:00")
        };

        var result = StorageBackupStore.Create(source, BackupRoot, Device, options: options);

        result.Manifest!.Source.Should().Be(options.Stick);
        StorageBackupStore.ReadManifest(result.ManifestPath!).Source.Should().Be(options.Stick);
        result.ManifestSha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(result.ManifestPath!))));
        StorageBackupStore.VerifyBackup(Path.GetDirectoryName(result.ManifestPath!)!, out var verifiedHash);
        verifiedHash.Should().Be(result.ManifestSha256);
        Directory.GetFiles(Path.GetDirectoryName(result.ManifestPath!)!, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void ACopyThatIsBeingRestoredFromIsNotHalfDeleted()
    {
        RoundTrip(Image(Block * 8, (Block, Block * 2)), out var result);
        var id = result.Manifest!.Id;

        using (StorageBackupStore.OpenGuarded(BackupRoot, id, StorageBackupStore.BlocksFileName, unbuffered: true))
        {
            StorageBackupStore.Delete(BackupRoot, id).Should().BeFalse();
            File.Exists(result.ManifestPath!).Should().BeTrue("the manifest goes only after the blocks could be deleted");
            StorageBackupStore.FindPending(BackupRoot).Should().ContainSingle();
        }

        StorageBackupStore.Delete(BackupRoot, id).Should().BeTrue();
        Directory.Exists(Path.Combine(BackupRoot, id)).Should().BeFalse();
    }

    [Fact]
    public void TheUnbufferedReaderGivesTheSameBytesAsTheFile()
    {
        var image = Image(Block * 700 + 123, (0, Block * 700 + 123));
        RoundTrip(image, out var result);

        using var blocks = StorageBackupStore.OpenGuarded(BackupRoot, result.Manifest!.Id, StorageBackupStore.BlocksFileName, unbuffered: true);

        StorageBackupStore.ComputeLogicalSha256(result.Manifest, blocks).Should().Be(result.Manifest.Sha256);
        // And once more from the start, as the restore does after the check.
        StorageBackupStore.ComputeLogicalSha256(result.Manifest, blocks).Should().Be(result.Manifest.Sha256);
    }

#pragma warning disable SYSLIB1054 // one call in a test; no generated marshalling needed
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
#pragma warning restore SYSLIB1054

    private static FileStream? TryCreateSparse(string path, long length)
    {
        var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        const uint fsctlSetSparse = 0x000900C4;
        if (!DeviceIoControl(file.SafeFileHandle, fsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            file.Dispose();
            File.Delete(path);
            return null;
        }

        file.SetLength(length);
        return file;
    }

    [Fact]
    public void OffsetsBeyondFourGibibytesRoundTrip()
    {
        const long length = 5L * 1024 * 1024 * 1024 + 4321;
        const long high = 4L * 1024 * 1024 * 1024 + 123_456;
        using var source = TryCreateSparse(Path.Combine(_root, "big-source.img"), length);
        using var target = TryCreateSparse(Path.Combine(_root, "big-target.img"), length);
        if (source is null || target is null)
        {
            // The temp volume cannot hold a sparse file; writing 5 GiB for real is not a unit test.
            return;
        }

        var low = RandomNumberGenerator.GetBytes(5000);
        var beyond = RandomNumberGenerator.GetBytes(3_000_000);
        var tail = RandomNumberGenerator.GetBytes(4321);
        low[0] |= 1;
        beyond[0] |= 1;
        beyond[^1] |= 1;
        tail[^1] |= 1;
        foreach (var (offset, data) in new[] { (0L, low), (high, beyond), (length - tail.Length, tail) })
        {
            source.Position = offset;
            source.Write(data);
        }

        source.Flush();
        var result = StorageBackupStore.Create(source, BackupRoot, Device,
            options: new StorageBackupOptions { FreeSpace = _ => long.MaxValue, MinimumFreeBytes = 0 });

        result.Manifest!.LogicalSizeBytes.Should().Be(length);
        result.Manifest.Extents.Should().Contain(extent => extent.Offset > uint.MaxValue);
        result.Manifest.StoredBytes.Should().BeLessThan(16L * 1024 * 1024);
        var directory = Path.GetDirectoryName(result.ManifestPath!)!;
        using (var blocks = File.OpenRead(Path.Combine(directory, StorageBackupStore.BlocksFileName)))
        {
            StorageBackupStore.Restore(StorageBackupStore.VerifyBackup(directory), blocks, target);
        }

        target.Length.Should().Be(length);
        foreach (var (offset, data) in new[] { (0L, low), (high, beyond), (length - tail.Length, tail) })
        {
            var read = new byte[data.Length];
            target.Position = offset;
            target.ReadExactly(read);
            read.AsSpan().SequenceEqual(data).Should().BeTrue($"the bytes at {offset}");
        }

        target.Position = 0;
        Convert.ToHexStringLower(SHA256.HashData(target)).Should().Be(result.Manifest.Sha256, "the whole restored image is the image that was read");
    }

    [Fact]
    public void TheBackupFolderIsNotOneOfTheCaches()
    {
        DexTorStorage.StorageBackupUnder(@"C:\Users\someone\AppData\Local\DexTor")
            .Should().Be(@"C:\Users\someone\AppData\Local\DexTor\storage-backup");
        DexTorStorage.StorageBackupFolder.Should().NotBe(DexTorStorage.LiveImageFolder)
            .And.NotBe("Runtime").And.NotBe("Release").And.NotBe("Provisioning");
    }
}
