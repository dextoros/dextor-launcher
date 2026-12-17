using FluentAssertions;
using Xunit;

using DexTor.Contracts;
using DexTor.Creator;

namespace DexTor.Launcher.Tests;

public sealed class UsbProvisionerClientTests
{
    [Fact]
    public void TheJournalIsKeptInTheLauncherUsersFolderWhoeverTheElevatedProcessRunsAs()
    {
        // The launcher writes it, from what the provisioner reports over the pipe; the
        // elevated process is told no folder at all.
        var startInfo = UsbProvisionerClient.BuildStartInfo(
            @"C:\Temp\request.json", new string('A', 64), "dextor-provision-test",
            Path.Combine(Path.GetTempPath(), "DexTorOS-Portable-win-x64.exe"));

        startInfo.Arguments.Should().NotContain("--journal");
        UsbProvisionerClient.JournalDirectory.Should().Be(DexTorStorage.Journal);
    }

    [Fact]
    public void JournalEntriesFromTheProvisionerAreWrittenByTheLauncherInTheSameFormat()
    {
        var directory = Directory.CreateTempSubdirectory("dextor-journal-").FullName;
        var requestId = Guid.NewGuid();
        var journal = Path.Combine(directory, "journal", $"{requestId:N}.log");
        var receiver = new UsbProvisionerClient.EventReceiver(requestId, journal, new InlineSink(_ => { }));
        var at = new DateTimeOffset(2026, 9, 24, 12, 0, 1, TimeSpan.Zero);
        try
        {
            receiver.Receive(new UsbProvisioningEvent(requestId, Journal: new UsbProvisioningJournalEntry(at, "provisioner 0.1.45 on Windows")));
            receiver.Receive(new UsbProvisioningEvent(requestId, Journal: new UsbProvisioningJournalEntry(
                at.AddSeconds(1), "interrupted:data-format DeviceBusy: line one\r\nline two", "interrupted:data-format", "DeviceBusy: line one\r\nline two")));
            // Another creation's entry, or anything not addressed to this one, is not ours to keep.
            receiver.Receive(new UsbProvisioningEvent(Guid.NewGuid(), Journal: new UsbProvisioningJournalEntry(at, "foreign", "foreign")));

            File.ReadAllLines(journal).Should().Equal(
                "2026-09-24T12:00:01.0000000+00:00 provisioner 0.1.45 on Windows",
                "2026-09-24T12:00:02.0000000+00:00 interrupted:data-format DeviceBusy: line one line two");
            using var state = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(journal, ".json")));
            state.RootElement.GetProperty("RequestId").GetGuid().Should().Be(requestId);
            state.RootElement.GetProperty("state").GetString().Should().Be("interrupted:data-format");
            state.RootElement.GetProperty("diagnosticDetail").GetString().Should().Contain("line two");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheProvisionersResultAndProgressAreTakenFromItsEvents()
    {
        var requestId = Guid.NewGuid();
        var reports = new List<CreatorActionService.CreatorStepProgress>();
        var receiver = new UsbProvisionerClient.EventReceiver(
            requestId, Path.Combine(Path.GetTempPath(), $"dextor-unused-{Guid.NewGuid():N}.log"), new InlineSink(reports.Add));

        receiver.Receive(new UsbProvisioningEvent(requestId, Progress: new UsbProvisioningProgress(
            requestId, UsbProvisioningStage.Verifying, DateTimeOffset.UtcNow, 10, 100)));
        receiver.Receive(new UsbProvisioningEvent(Guid.NewGuid(), Result: new UsbProvisioningResult(
            Guid.NewGuid(), UsbProvisioningStatus.Complete, "somebody else's result")));
        receiver.Result.Should().BeNull("a result for another request is not this creation's outcome");
        receiver.Receive(new UsbProvisioningEvent(requestId, Result: new UsbProvisioningResult(
            requestId, UsbProvisioningStatus.InterruptedAfterDiskChange, "The device is not ready.")));

        receiver.Cursor.Stage.Should().Be(UsbProvisioningStage.Verifying);
        reports.Should().ContainSingle().Which.Step.Should().Be(CreatorStep.VerifyUsb);
        receiver.Result!.Status.Should().Be(UsbProvisioningStatus.InterruptedAfterDiskChange);
    }

    [Fact]
    public void TheProvisionersOwnAccountOfAFailureLandsInTheJournal()
    {
        var journal = Path.Combine(Path.GetTempPath(), "dextor-journal-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            UsbProvisionerClient.RecordDiagnostic(journal, "Unspecified at WritingSystemImage: System.IO.IOException hresult=0x80070001: Incorrect function.");
            UsbProvisionerClient.RecordDiagnostic(journal, null);

            File.ReadAllLines(journal).Should().ContainSingle()
                .Which.Should().Contain("result:").And.Contain("WritingSystemImage").And.Contain("0x80070001");
        }
        finally
        {
            File.Delete(journal);
        }
    }

    [Fact]
    public void BytesWithinOneStageReachTheWizardNotOnlyStageChanges()
    {
        var requestId = Guid.NewGuid();
        var reports = new List<CreatorActionService.CreatorStepProgress>();
        var sink = new InlineSink(reports.Add);
        var cursor = new UsbProvisionerClient.ProgressCursor();
        UsbProvisioningProgress Update(long done, int second) => new(requestId, UsbProvisioningStage.WritingSystemImage,
            new DateTimeOffset(2026, 9, 24, 12, 0, second, TimeSpan.Zero), done, 4000);

        UsbProvisionerClient.ReportProgress(Update(1000, 1), requestId, cursor, sink);
        UsbProvisionerClient.ReportProgress(Update(1000, 1), requestId, cursor, sink);
        UsbProvisionerClient.ReportProgress(Update(2000, 2), requestId, cursor, sink);
        UsbProvisionerClient.ReportProgress(Update(3000, 3) with { RequestId = Guid.NewGuid() }, requestId, cursor, sink);

        reports.Select(report => report.BytesDone).Should().Equal(1000, 2000);
        reports.Should().OnlyContain(report => report.BytesTotal == 4000 && report.Step == CreatorStep.WriteSystemImage);
    }

    private sealed class InlineSink(Action<CreatorActionService.CreatorStepProgress> report) : IProgress<CreatorActionService.CreatorStepProgress>
    {
        public void Report(CreatorActionService.CreatorStepProgress value) => report(value);
    }

    [Fact]
    public void AFaultyStickIsNamedWithWhereTheWriteStopped()
    {
        var result = new UsbProvisioningResult(Guid.NewGuid(), UsbProvisioningStatus.InterruptedAfterDiskChange,
            "The selected USB is present but stopped accepting data.", Failure: UsbProvisioningFailure.DeviceFaulty,
            FailureOffsetBytes: 1_395_864_371);

        var failure = UsbProvisionerClient.BuildProvisioningFailure(result, @"E:\", CreatorActionService.CreateTransaction());

        failure.ErrorMessageKey.Should().Be("launcher.create.error.device.faulty_at");
        failure.ErrorMessageArgs!["at"].Should().Be("1.3 GB");
        CreatorActionService.GetCreateErrorSolutionKey(failure.ErrorMessageKey).Should().Be("launcher.action.create.solution.device.faulty_at");
        foreach (var language in new[] { "en", "ru", "uk" })
        {
            var localizer = new DexTor.Application.Localizer(language);
            localizer.T(failure.ErrorMessageKey!, failure.ErrorMessageArgs).Should().Contain("1.3 GB");
            localizer.T("launcher.action.create.solution.device.faulty_at").Should().Contain("H2testw");
        }
    }
    [Fact]
    public void PortableLauncherRestartsItselfElevatedInsteadOfShippingASecondExecutable()
    {
        var launcher = Path.Combine(Path.GetTempPath(), "DexTorOS-Portable-win-x64.exe");

        var startInfo = UsbProvisionerClient.BuildStartInfo(
            @"C:\Temp\request.json",
            new string('A', 64),
            "dextor-provision-test",
            launcher);

        startInfo.FileName.Should().Be(launcher);
        startInfo.Verb.Should().Be("runas");
        startInfo.UseShellExecute.Should().BeTrue();
        startInfo.Arguments.Should().StartWith(DexTor.Provisioner.ProvisionerCommand.ModeArgument + " ");
        startInfo.Arguments.Should().Contain("--request \"C:\\Temp\\request.json\"");
        startInfo.Arguments.Should().Contain("--execute");
    }

    /// <summary>Runs the provisioner command in this process against a launcher-side pipe.</summary>
    private static async Task<(int ExitCode, UsbProvisionerClient.EventReceiver Receiver)> RunProvisionerAsync(
        Guid requestId,
        Func<string, string[]> arguments)
    {
        await using var pipe = ProvisionerPipeServer.Create(requestId);
        var receiver = new UsbProvisionerClient.EventReceiver(
            requestId, Path.Combine(Path.GetTempPath(), $"dextor-unused-{Guid.NewGuid():N}.log"), new InlineSink(_ => { }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reading = pipe.ReadEventsAsync(receiver.Receive, timeout.Token);

        var exitCode = await DexTor.Provisioner.ProvisionerCommand.RunAsync(arguments(pipe.Name));

        await reading;
        return (exitCode, receiver);
    }

    [Fact]
    public async Task ProvisionModeWithoutExecuteSwitchReportsARejectionAndWritesNoFile()
    {
        var directory = Directory.CreateTempSubdirectory("dextor-provision-").FullName;
        try
        {
            var request = Path.Combine(directory, "request.json");
            var requestId = Guid.Parse("00000000-0000-0000-0000-000000000001");
            await File.WriteAllTextAsync(request, "{\"requestId\":\"00000000-0000-0000-0000-000000000001\"}");

            var (exitCode, receiver) = await RunProvisionerAsync(requestId, pipe => ["--request", request, "--pipe", pipe]);

            exitCode.Should().Be(1);
            receiver.Result!.Status.Should().Be(UsbProvisioningStatus.Rejected);
            receiver.Result.Message.Should().Contain("--execute");
            Directory.GetFileSystemEntries(directory).Should().Equal([request], "the elevated process writes nothing beside the request");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ARequestSwappedWhileThePromptWasUpIsRejectedBeforeAnythingIsTouched()
    {
        var directory = Directory.CreateTempSubdirectory("dextor-provision-").FullName;
        try
        {
            var requestPath = Path.Combine(directory, "request.json");
            var request = new UsbProvisioningRequest(
                Guid.NewGuid(),
                new UsbPhysicalIdentity(7, "id", "serial", 64L * 1024 * 1024 * 1024, "USB", "Test USB", false, false, false),
                Path.Combine(directory, "image.iso"),
                new string('a', 64),
                32L * 1024 * 1024 * 1024,
                true);
            var confirmed = System.Text.Encoding.UTF8.GetBytes(UsbProvisioningSerializer.SerializeRequest(request));
            var confirmedSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(confirmed));
            // What another program of the same user writes over it while Windows is asking.
            await File.WriteAllTextAsync(requestPath, UsbProvisioningSerializer.SerializeRequest(
                request with { Device = request.Device with { DiskNumber = 3 }, SystemImagePath = @"C:\other\foreign.iso" }));

            var (swapped, swappedReceiver) = await RunProvisionerAsync(request.RequestId, pipe =>
                ["--request", requestPath, "--request-sha256", confirmedSha256, "--pipe", pipe, "--execute"]);
            var (unbound, unboundReceiver) = await RunProvisionerAsync(request.RequestId, pipe =>
                ["--request", requestPath, "--pipe", pipe, "--execute"]);

            swapped.Should().Be(1);
            swappedReceiver.Result!.Status.Should().Be(UsbProvisioningStatus.Rejected);
            swappedReceiver.Result.Message.Should().Contain("changed after it was confirmed");
            swappedReceiver.Cursor.Stage.Should().BeNull("no stage of the creation was entered");
            unbound.Should().Be(1);
            unboundReceiver.Result!.Message.Should().Contain("not bound");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ElevatedCommandIsBoundToItsRequestAndGivenNoPathToWriteTo()
    {
        var startInfo = UsbProvisionerClient.BuildStartInfo(
            @"C:\Temp\request.json",
            new string('A', 64),
            "dextor-provision-test");

        startInfo.UseShellExecute.Should().BeTrue();
        startInfo.Verb.Should().Be("runas");
        startInfo.WindowStyle.Should().Be(System.Diagnostics.ProcessWindowStyle.Hidden);
        Path.IsPathFullyQualified(startInfo.FileName).Should().BeTrue("an elevated start never goes by a bare name");
        startInfo.Arguments.Should().Contain("--request \"C:\\Temp\\request.json\"");
        startInfo.Arguments.Should().Contain("--request-sha256 " + new string('A', 64));
        startInfo.Arguments.Should().Contain("--pipe dextor-provision-test");
        startInfo.Arguments.Should().Contain("--execute");
        startInfo.Arguments.Should().NotContain("--result").And.NotContain("--progress").And.NotContain("--journal");
    }

    [Fact]
    public async Task ThePipeIsOpenToThisUserAndAdministratorsOnlyAndCannotBeDoubled()
    {
        var requestId = Guid.NewGuid();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        await using var pipe = ProvisionerPipeServer.Create(requestId);
        {
            pipe.Name.Should().MatchRegex($"^dextor-provision-{requestId:N}-[0-9A-F]{{32}}$");
            await using (var another = ProvisionerPipeServer.Create(requestId))
            {
                another.Name.Should().NotBe(pipe.Name, "the name carries fresh random bits each time");
            }

            // A second pipe under the same name - what a program lying in wait would create.
            var second = () => new System.IO.Pipes.NamedPipeServerStream(
                pipe.Name, System.IO.Pipes.PipeDirection.In, System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances);
            second.Should().Throw<Exception>().Which.Should().Match(e => e is IOException || e is UnauthorizedAccessException);

            var rules = pipe.GetAccessRules();
            rules.Where(rule => rule.AccessControlType == System.Security.AccessControl.AccessControlType.Allow)
                .Select(rule => rule.IdentityReference.Value)
                .Should().BeEquivalentTo([identity.User!.Value, "S-1-5-32-544"]);
            rules.Should().Contain(rule => rule.AccessControlType == System.Security.AccessControl.AccessControlType.Deny
                && rule.IdentityReference.Value == "S-1-5-2", "the pipe is never reachable over the network");
        }
    }

    [Fact]
    public void ProvisionerProgressStagesMapToVisibleCreatorStepsAndLocalizedMessages()
    {
        UsbProvisionerClient.MapStage(UsbProvisioningStage.CleaningDisk).Should().Be(CreatorStep.FormatUsb);
        UsbProvisionerClient.MapStage(UsbProvisioningStage.WritingSystemImage).Should().Be(CreatorStep.WriteSystemImage);
        UsbProvisionerClient.MapStage(UsbProvisioningStage.CreatingPrivateStorage).Should().Be(CreatorStep.CreateDataImage);
        UsbProvisionerClient.MapStage(UsbProvisioningStage.Verifying).Should().Be(CreatorStep.VerifyUsb);
        UsbProvisionerClient.StageMessageKey(UsbProvisioningStage.WaitingForDataVolume)
            .Should().Be("launcher.wizard.create.provisioner_waitingfordatavolume");
    }

    [Theory]
    [InlineData(UsbProvisioningStatus.FailedBeforeDiskChange, "launcher.create.error.safety.unchanged")]
    [InlineData(UsbProvisioningStatus.InterruptedAfterDiskChange, "launcher.create.error.safety.possibly_modified")]
    public void ProvisioningFailureIsNotReportedAsAReleaseError(
        UsbProvisioningStatus status,
        string expectedSafetyKey)
    {
        // As the provisioner reports it: a result that stopped before the first disk change says so itself.
        var result = new UsbProvisioningResult(Guid.NewGuid(), status, "The device is not ready.",
            DiskUnchanged: status != UsbProvisioningStatus.InterruptedAfterDiskChange);

        var mapped = UsbProvisionerClient.BuildProvisioningFailure(
            result,
            @"PhysicalDrive7",
            CreatorActionService.CreateTransaction());

        mapped.ErrorMessageKey.Should().Be("launcher.create.error.provisioning");
        mapped.ErrorMessageArgs.Should().Contain("error", "The device is not ready.");
        mapped.ErrorSafetyMessageKey.Should().Be(expectedSafetyKey);
    }

    [Fact]
    public void ProvisionerUsesAlreadyPreparedLocalImageInsteadOfEmptyReleaseCachePath()
    {
        var image = Path.GetTempFileName();
        try
        {
            var config = new CreatorActionService.ReleaseConfig(
                image,
                new string('a', 64),
                Path.Combine(Path.GetTempPath(), "DexTor", "Release", "system.img"));

            UsbProvisionerClient.ResolveSystemImagePath(config).Should().Be(image);
        }
        finally
        {
            File.Delete(image);
        }
    }

    [Fact]
    public async Task MissingPreparedImageIncludesErrorArgumentForLocalizedMessage()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.iso");
        var usb = new UsbDriveSnapshot(
            string.Empty,
            string.Empty,
            "RAW",
            64L * 1024 * 1024 * 1024,
            null,
            true,
            true,
            new UsbPhysicalIdentity(7, "id", "serial", 64L * 1024 * 1024 * 1024, "USB", "Test USB", false, false, false));

        var result = await UsbProvisionerClient.CreateAsync(
            usb,
            missing,
            new string('a', 64),
            new Progress<CreatorActionService.CreatorStepProgress>());

        result.Success.Should().BeFalse();
        result.ErrorMessageKey.Should().Be("launcher.create.error.release");
        result.ErrorMessageArgs.Should().ContainKey("error");
        result.ErrorMessageArgs!["error"].Should().NotContain("{error}");
    }

    [Fact]
    public async Task StoppingAskedForIsPassedToTheElevatedProvisionerAndEndsItsRun()
    {
        var marker = Path.Combine(Path.GetTempPath(), "dextor-cancel-" + Guid.NewGuid().ToString("N"));
        using var cancellation = new CancellationTokenSource();
        try
        {
            UsbProvisionerClient.BuildStartInfo(@"C:\Temp\request.json", new string('A', 64), "dextor-provision-test", cancelPath: marker)
                .Arguments.Should().Contain($"--cancel \"{marker}\"");
            using var watch = DexTor.Provisioner.ProvisionerCommand.WatchForCancelFile(marker, cancellation);
            await Task.Delay(400);
            cancellation.IsCancellationRequested.Should().BeFalse();

            await File.WriteAllTextAsync(marker, string.Empty);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!cancellation.IsCancellationRequested && DateTime.UtcNow < deadline) await Task.Delay(50);

            cancellation.IsCancellationRequested.Should().BeTrue();
        }
        finally
        {
            File.Delete(marker);
        }
    }

    [Theory]
    [InlineData(UsbProvisioningStatus.InterruptedAfterDiskChange, "launcher.create.error.safety.possibly_modified")]
    [InlineData(UsbProvisioningStatus.FailedBeforeDiskChange, "launcher.create.error.safety.unchanged")]
    public void AStoppedCreationIsSaidToBeStoppedNotFailed(UsbProvisioningStatus status, string expectedSafety)
    {
        var failure = UsbProvisionerClient.BuildProvisioningFailure(
            new UsbProvisioningResult(Guid.NewGuid(), status, "USB creation was cancelled.",
                DiskUnchanged: status != UsbProvisioningStatus.InterruptedAfterDiskChange), @"E:\", CreatorActionService.CreateTransaction());

        var stopped = UsbProvisionerClient.AsCancelled(failure);

        stopped.ErrorMessageKey.Should().Be("launcher.create.error.cancelled");
        stopped.ErrorSafetyMessageKey.Should().Be(expectedSafety);
        CreatorActionService.GetCreateErrorSolutionKey(stopped.ErrorMessageKey).Should().Be("launcher.action.create.solution.cancelled");
        foreach (var language in new[] { "en", "ru", "uk" })
        {
            var localizer = new DexTor.Application.Localizer(language);
            foreach (var key in new[] { "launcher.create.error.cancelled", "launcher.action.create.solution.cancelled", "launcher.wizard.create.abort_confirm" })
            {
                localizer.T(key).Should().NotBe(key);
            }
        }
    }

    [Fact]
    public void NothingToStopWhenNoCreationIsRunning()
    {
        UsbProvisionerClient.RequestCancel().Should().BeFalse();
    }
}
