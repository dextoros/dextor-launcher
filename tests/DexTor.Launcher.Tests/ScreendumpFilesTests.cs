using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DexTor.Qemu;
using FluentAssertions;
using Xunit;

using DexTor.SessionHost;

namespace DexTor.Launcher.Tests;

/// <summary>
/// Where screendumps are written and that none stays behind: the private per-session folder,
/// deletes that are tried again, a dump QEMU writes after its reply timed out, and the sweeps
/// at start and at the end of a session.
/// </summary>
public sealed class ScreendumpFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dextor-dump-tests-" + Guid.NewGuid().ToString("N"));

    public ScreendumpFilesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static void WriteDump(string path, int width = 1280, int height = 800)
    {
        var header = Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        file.Write(header);
        file.Write(new byte[width * height * 3]);
    }

    [Fact]
    public void TheSessionFolderIsReadableByTheCurrentUserOnly()
    {
        var session = Guid.NewGuid();

        var folder = ScreendumpFiles.CreateSessionFolder(_root, session);

        folder.Should().Be(Path.Combine(_root, "display", session.ToString("N")));
        var user = WindowsIdentity.GetCurrent().User!;
        foreach (var directory in new[] { folder!, Path.Combine(_root, "display") })
        {
            var security = new DirectoryInfo(directory).GetAccessControl();
            security.AreAccessRulesProtected.Should().BeTrue("nothing is inherited from %LOCALAPPDATA%");
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToArray();
            rules.Should().NotBeEmpty();
            rules.Should().OnlyContain(rule => rule.IdentityReference.Equals(user) && rule.AccessControlType == AccessControlType.Allow);
        }

        // A dump QEMU writes there takes the folder's list.
        var dump = Path.Combine(folder!, ScreendumpFiles.NewFileName());
        WriteDump(dump, 4, 4);
        new FileInfo(dump).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Should().OnlyContain(rule => rule.IdentityReference.Equals(user));
    }

    [Fact]
    public void AFolderMadeBeforeGetsThePrivateListAgain()
    {
        var session = Guid.NewGuid();
        var folder = Path.Combine(_root, "display", session.ToString("N"));
        Directory.CreateDirectory(folder);
        new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected.Should().BeFalse();

        ScreendumpFiles.CreateSessionFolder(_root, session).Should().Be(folder);

        new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
    }

    [Fact]
    public async Task ADeleteThatFailsIsTriedAgainUntilTheFileIsFree()
    {
        var path = Path.Combine(_root, ScreendumpFiles.NewFileName());
        WriteDump(path, 4, 4);
        // A scanner holding the file without FILE_SHARE_DELETE: the first delete fails.
        var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ScreendumpFiles.TryDelete(path).Should().BeFalse();

        var deletion = ScreendumpFiles.DeleteWithRetryAsync(path, Enumerable.Repeat(TimeSpan.FromMilliseconds(100), 30).ToArray());
        await Task.Delay(400);
        File.Exists(path).Should().BeTrue();
        await holder.DisposeAsync();

        (await deletion.WaitAsync(Wait)).Should().BeTrue();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task AFileThatStaysHeldIsReportedNotSwallowed()
    {
        var path = Path.Combine(_root, ScreendumpFiles.NewFileName());
        WriteDump(path, 4, 4);
        await using var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        (await ScreendumpFiles.DeleteWithRetryAsync(path, [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)])).Should().BeFalse();
        ScreendumpFiles.RetryDelays.Should().HaveCountGreaterThan(3);
    }

    [Fact]
    public void TheSweepRemovesLeftoverDumpsFromTempAndEverySessionFolder()
    {
        var temp = Path.Combine(_root, "temp");
        var root = Path.Combine(_root, "dextor");
        Directory.CreateDirectory(temp);
        var oldTempDump = Path.Combine(temp, "dextor-display-0123456789abcdef0123456789abcdef.ppm");
        var unrelated = Path.Combine(temp, "holiday.ppm");
        WriteDump(oldTempDump, 4, 4);
        WriteDump(unrelated, 4, 4);
        var crashed = ScreendumpFiles.CreateSessionFolder(root, Guid.NewGuid())!;
        var crashedDump = Path.Combine(crashed, ScreendumpFiles.NewFileName());
        WriteDump(crashedDump, 4, 4);
        var looseDump = Path.Combine(ScreendumpFiles.DisplayRoot(root), ScreendumpFiles.NewFileName());
        WriteDump(looseDump, 4, 4);

        var report = ScreendumpFiles.Sweep(root, temp);

        report.Should().Be(new ScreendumpSweepReport(3, 0));
        File.Exists(oldTempDump).Should().BeFalse();
        File.Exists(crashedDump).Should().BeFalse();
        File.Exists(looseDump).Should().BeFalse();
        Directory.Exists(crashed).Should().BeFalse("the empty session folder goes too");
        File.Exists(unrelated).Should().BeTrue("only DexTor's own dumps are touched");
    }

    [Fact]
    public void TheEndOfASessionSweepsItsOwnFolderAndTempButNoOtherSession()
    {
        var temp = Path.Combine(_root, "temp");
        var root = Path.Combine(_root, "dextor");
        Directory.CreateDirectory(temp);
        var tempDump = Path.Combine(temp, ScreendumpFiles.NewFileName());
        WriteDump(tempDump, 4, 4);
        var ended = ScreendumpFiles.CreateSessionFolder(root, Guid.NewGuid())!;
        var endedDump = Path.Combine(ended, ScreendumpFiles.NewFileName());
        WriteDump(endedDump, 4, 4);
        var running = ScreendumpFiles.CreateSessionFolder(root, Guid.NewGuid())!;
        var runningDump = Path.Combine(running, ScreendumpFiles.NewFileName());
        WriteDump(runningDump, 4, 4);

        ScreendumpFiles.SweepSession(ended, temp).Should().Be(new ScreendumpSweepReport(2, 0));

        File.Exists(tempDump).Should().BeFalse();
        Directory.Exists(ended).Should().BeFalse();
        File.Exists(runningDump).Should().BeTrue("a start redone with another profile may be reading it");
    }

    [Fact]
    public void ASweepCountsWhatItCouldNotRemove()
    {
        var temp = Path.Combine(_root, "temp");
        Directory.CreateDirectory(temp);
        var held = Path.Combine(temp, ScreendumpFiles.NewFileName());
        WriteDump(held, 4, 4);
        using var holder = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read);

        ScreendumpFiles.Sweep(null, temp).Should().Be(new ScreendumpSweepReport(0, 1));
    }

    [Fact]
    public void TheLauncherSweepsAtStartAndTheSessionHostWhenQemuHasGone()
    {
        var program = File.ReadAllText(SourcePath("src", "DexTor.Launcher", "Program.cs"));
        program.Should().Contain("ScreendumpFiles.SweepAtStart();");
        var host = File.ReadAllText(SourcePath("src", "DexTor.SessionHost", "SessionHostService.cs"));
        host.Should().Contain("process.Exited += (_, _) => _ = Task.Run(() => ScreendumpFiles.SweepSession(dumpFolder, Path.GetTempPath()));");
        host.Should().NotContain("GuestDisplay.ReadAsync(channel, token)", "every look goes through the gate");
        File.ReadAllText(SourcePath("src", "DexTor.SessionHost", "GuestDisplay.cs")).Should().NotContain("Path.GetTempPath()");
    }

    private static string SourcePath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DexTor.sln"))) directory = directory.Parent;
        directory.Should().NotBeNull();
        return Path.Combine([directory!.FullName, .. parts]);
    }

    /// <summary>A QEMU that answers screendump on the test's cue.</summary>
    private sealed class FakeQmp : TextWriter
    {
        private readonly BlockingCollection<string?> _replies = [];

        public BlockingCollection<(string Id, string Filename)> Screendumps { get; } = [];

        public override Encoding Encoding => Encoding.UTF8;

        public TextReader Reader => new RepliesReader(_replies);

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            using var command = JsonDocument.Parse(buffer.ToString());
            var root = command.RootElement;
            if (root.GetProperty("execute").GetString() == "screendump")
            {
                Screendumps.Add((root.GetProperty("id").GetString()!, root.GetProperty("arguments").GetProperty("filename").GetString()!), CancellationToken.None);
            }

            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Reply(string id) => _replies.Add($$"""{"return":{},"id":"{{id}}"}""");

        public void EndOfStream() => _replies.Add(null);

        private sealed class RepliesReader(BlockingCollection<string?> lines) : TextReader
        {
            public override string? ReadLine() => lines.Take();

            public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
                new(Task.Run(() => lines.Take(cancellationToken), cancellationToken));
        }
    }

    [Fact]
    public async Task ADumpIsReadFromThePrivateFolderAndGoneWhenTheLookReturns()
    {
        var folder = ScreendumpFiles.CreateSessionFolder(_root, Guid.NewGuid())!;
        var qemu = new FakeQmp();
        await using var qmp = new QmpSession(qemu.Reader, qemu);
        qmp.Start();
        Task? cleanup = null;

        var look = GuestDisplay.ReadAsync(qmp, folder, CancellationToken.None, cleanup: task => cleanup = task);
        qemu.Screendumps.TryTake(out var dump, Wait).Should().BeTrue();
        Path.GetDirectoryName(dump.Filename).Should().Be(folder);
        WriteDump(dump.Filename, 720, 400);
        qemu.Reply(dump.Id);

        (await look.WaitAsync(Wait)).Should().Be(GuestScreen.TextMode);
        await cleanup!.WaitAsync(Wait);
        File.Exists(dump.Filename).Should().BeFalse();
    }

    [Fact]
    public async Task ADumpQemuWritesAfterTheTimeoutIsDeletedOnceQemuAnswers()
    {
        var folder = ScreendumpFiles.CreateSessionFolder(_root, Guid.NewGuid())!;
        var qemu = new FakeQmp();
        await using var qmp = new QmpSession(qemu.Reader, qemu);
        qmp.Start();
        Task? cleanup = null;

        var look = GuestDisplay.ReadAsync(qmp, folder, CancellationToken.None, TimeSpan.FromMilliseconds(200), task => cleanup = task);
        qemu.Screendumps.TryTake(out var dump, Wait).Should().BeTrue();

        // QEMU is slow: the look gives up first and deletes nothing, since nothing is there yet.
        (await look.WaitAsync(Wait)).Should().Be(GuestScreen.Unknown);
        File.Exists(dump.Filename).Should().BeFalse();

        // Then QEMU writes the dump - up to 0.1.46 it stayed in %TEMP% for good - and answers.
        WriteDump(dump.Filename);
        await Task.Delay(300);
        cleanup!.IsCompleted.Should().BeFalse("the dump is deleted only once QEMU has finished with it");
        qemu.Reply(dump.Id);

        await cleanup.WaitAsync(Wait);
        File.Exists(dump.Filename).Should().BeFalse();
    }

    [Fact]
    public async Task ADumpOfAQemuThatNeverAnswersIsDeletedWhenItsChannelCloses()
    {
        var folder = ScreendumpFiles.CreateSessionFolder(_root, Guid.NewGuid())!;
        var qemu = new FakeQmp();
        await using var qmp = new QmpSession(qemu.Reader, qemu);
        qmp.Start();
        Task? cleanup = null;

        var look = GuestDisplay.ReadAsync(qmp, folder, CancellationToken.None, TimeSpan.FromMilliseconds(200), task => cleanup = task);
        qemu.Screendumps.TryTake(out var dump, Wait).Should().BeTrue();
        (await look.WaitAsync(Wait)).Should().Be(GuestScreen.Unknown);
        WriteDump(dump.Filename);

        qemu.EndOfStream();

        await cleanup!.WaitAsync(Wait);
        File.Exists(dump.Filename).Should().BeFalse();
    }
}
