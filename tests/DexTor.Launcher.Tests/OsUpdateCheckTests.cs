using System.Text;
using DexTor.Contracts;
using FluentAssertions;
using Xunit;

namespace DexTor.Launcher.Tests;

/// <summary>When a verified stick is offered a newer DexTor OS, and when the question is left alone.</summary>
public sealed class OsUpdateCheckTests : IDisposable
{
    private static readonly string StickSha = new('a', 64);
    private static readonly string ServerSha = new('b', 64);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "dextor-update-check-" + Guid.NewGuid().ToString("N"));

    public OsUpdateCheckTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch (IOException) { }
    }

    private static ImageVersion? V(string? text) => ImageVersion.TryParse(text);

    private static PublishedRelease Server(string? version, string sha256, bool accepted = true) =>
        new(version is null ? "latest.iso" : $"DextorOS_{version.Replace('.', '_')}.iso", sha256, V(version), accepted);

    [Theory]
    // installed, server, same image, ledger accepts, expected
    [InlineData("1.1.49", "1.1.50", false, true, OsUpdateStatus.UpdateAvailable)]
    [InlineData("1.1.49", "1.2", false, true, OsUpdateStatus.UpdateAvailable)]
    [InlineData("1.1.49", "1.1.49", true, true, OsUpdateStatus.UpToDate)]
    [InlineData("1.1.49", "1.1.50", true, true, OsUpdateStatus.UpToDate)] // the signed hash decides, not the name
    [InlineData("1.1.50", "1.1.49", false, true, OsUpdateStatus.NotOffered)] // the server is older
    [InlineData("1.1.49", "1.1.49", false, true, OsUpdateStatus.NotOffered)] // same version, other bytes
    [InlineData("1.1.49", "1.1.50", false, false, OsUpdateStatus.NotOffered)] // known here as an older image renamed
    [InlineData("1.1.49", null, false, true, OsUpdateStatus.CannotCheck)] // a name without a version
    [InlineData(null, "1.1.50", false, true, OsUpdateStatus.UpdateAvailable)] // unknown stick, another signed image
    [InlineData(null, null, false, true, OsUpdateStatus.UpdateAvailable)]
    [InlineData(null, "1.1.48", false, false, OsUpdateStatus.NotOffered)] // unknown stick, but the ledger knows better
    [InlineData(null, "1.1.50", true, true, OsUpdateStatus.UpToDate)]
    public void TheDecisionTable(string? installed, string? server, bool sameImage, bool ledgerAccepts, OsUpdateStatus expected)
    {
        var decision = OsUpdateCheck.Decide(V(installed), StickSha, Server(server, sameImage ? StickSha : ServerSha, ledgerAccepts));

        decision.Status.Should().Be(expected);
        decision.IsAvailable.Should().Be(expected == OsUpdateStatus.UpdateAvailable);
        if (expected == OsUpdateStatus.UpdateAvailable)
        {
            (decision.Installed?.ToString()).Should().Be(V(installed)?.ToString());
            (decision.Available?.ToString()).Should().Be(V(server)?.ToString());
        }
    }

    [Fact]
    public void WithoutAVerifiedAnswerFromTheServerNothingIsDecided()
    {
        OsUpdateCheck.Decide(V("1.1.49"), StickSha, null).Status.Should().Be(OsUpdateStatus.CannotCheck);
        OsUpdateCheck.Decide(V("1.1.49"), StickSha, Server("1.1.50", "not a hash")).Status.Should().Be(OsUpdateStatus.CannotCheck);
        OsUpdateCheck.Decide(V("1.1.49"), null, Server("1.1.50", ServerSha)).Status.Should().Be(OsUpdateStatus.CannotCheck);
        OsUpdateCheck.Decide(V("1.1.49"), "short", Server("1.1.50", ServerSha)).Status.Should().Be(OsUpdateStatus.CannotCheck);
    }

    [Fact]
    public void TheHashComparisonIgnoresCase()
    {
        OsUpdateCheck.Decide(null, StickSha.ToUpperInvariant(), Server("1.1.50", StickSha)).Status.Should().Be(OsUpdateStatus.UpToDate);
    }

    private static byte[] DeviceJson(string? version, string? sha256 = null) => Encoding.UTF8.GetBytes(
        "{\"state\":\"ready\",\"format\":3,"
        + $"\"systemImageSha256\":\"{sha256 ?? StickSha}\","
        + (version is null ? string.Empty : $"\"systemImageVersion\":\"{version}\",\"systemImageFileName\":\"DextorOS_{version.Replace('.', '_')}.iso\",")
        + "\"dataImagePath\":\"DEXTOR\\\\storage\\\\data.img\",\"dataImageSizeBytes\":2147483648,\"dataImageValidDataExtended\":true}");

    [Fact]
    public void TheVersionIsReadFromTheSticksMetadata()
    {
        var installed = OsUpdateCheck.ParseInstalled(DeviceJson("1.1.49"), ledger: null)!;

        installed.Version!.ToString().Should().Be("1.1.49");
        installed.Sha256.Should().Be(StickSha);
        installed.DataImageRelativePath.Should().Be(@"DEXTOR\storage\data.img");
        installed.DataImageSizeBytes.Should().Be(2147483648);
    }

    [Fact]
    public void AStickWithoutAVersionIsNamedByThisComputersLedgerAndElseStaysUnknown()
    {
        var ledger = new ImageVersionLedger(Path.Combine(_temp, "image-versions.json"));
        OsUpdateCheck.ParseInstalled(DeviceJson(null), ledger)!.Version.Should().BeNull("nothing was verified here yet");

        ledger.Record("DextorOS_1_1_48.iso", StickSha);

        OsUpdateCheck.ParseInstalled(DeviceJson(null), ledger)!.Version!.ToString().Should().Be("1.1.48");
        OsUpdateCheck.ParseInstalled(DeviceJson("1.1.49"), ledger)!.Version!.ToString().Should().Be("1.1.49", "the stick's own record comes first");
        OsUpdateCheck.ParseInstalled(DeviceJson(null, new string('c', 64)), ledger)!.Version.Should().BeNull();
        ledger.FindVersion(StickSha.ToUpperInvariant())!.ToString().Should().Be("1.1.48");
        ledger.FindVersion(null).Should().BeNull();
    }

    [Fact]
    public void WhatProvesACopyRedundantIsReadFromTheSticksMetadata()
    {
        var json = Encoding.UTF8.GetBytes(
            "{\"state\":\"ready\",\"format\":3,\"requestId\":\"5b0c7d0e-1111-2222-3333-444455556666\","
            + $"\"systemImageSha256\":\"{StickSha}\",\"dataImagePath\":\"DEXTOR\\\\storage\\\\data.img\",\"dataImageSizeBytes\":2147483648,"
            + $"\"storageRestoredFrom\":{{\"backupId\":\"{new string('0', 32)}\",\"sha256\":\"{ServerSha}\"}},"
            + "\"verifiedUtc\":\"2026-11-27T12:00:00+00:00\"}");

        var installed = OsUpdateCheck.ParseInstalled(json, ledger: null)!;

        installed.IsReady.Should().BeTrue();
        installed.RequestId.Should().Be("5b0c7d0e-1111-2222-3333-444455556666");
        installed.VerifiedUtc.Should().Be("2026-11-27T12:00:00+00:00");
        installed.RestoredFromBackupId.Should().Be(new string('0', 32));
        installed.RestoredStorageSha256.Should().Be(ServerSha);

        var plain = OsUpdateCheck.ParseInstalled(DeviceJson("1.1.49"), ledger: null)!;
        plain.IsReady.Should().BeTrue();
        plain.RequestId.Should().BeNull("a stick without an id proves nothing");
        plain.RestoredFromBackupId.Should().BeNull();
        OsUpdateCheck.ParseInstalled(Encoding.UTF8.GetBytes("{\"state\":\"verifying\"}"), ledger: null)!.IsReady.Should().BeFalse();
    }

    [Fact]
    public void AnUnknownVersionFallsBackToComparingTheSignedHash()
    {
        var installed = OsUpdateCheck.ParseInstalled(DeviceJson(null), ledger: null)!;

        OsUpdateCheck.Decide(installed.Version, installed.Sha256, Server("1.1.50", ServerSha)).Status.Should().Be(OsUpdateStatus.UpdateAvailable);
        OsUpdateCheck.Decide(installed.Version, installed.Sha256, Server("1.1.50", StickSha)).Status.Should().Be(OsUpdateStatus.UpToDate);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"state\":\"ready\"}")]
    [InlineData("{\"systemImageSha256\":\"zz\",\"systemImageVersion\":\"1.1.49\"}")]
    public void MetadataThatSaysNothingUsableGivesNoImageToCompare(string json)
    {
        var installed = OsUpdateCheck.ParseInstalled(Encoding.UTF8.GetBytes(json), ledger: null);

        (installed?.Sha256).Should().BeNull();
    }

    private string MakeStick(string? version)
    {
        var root = Path.Combine(_temp, "stick-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "DEXTOR", "metadata"));
        File.WriteAllBytes(Path.Combine(root, "DEXTOR", "metadata", "device.json"), DeviceJson(version));
        return root;
    }

    [Fact]
    public async Task ANewerSignedImageOnTheServerIsOffered()
    {
        var decision = await OsUpdateCheck.CheckAsync(
            MakeStick("1.1.49"), _ => Task.FromResult<PublishedRelease?>(Server("1.1.50", ServerSha)), null, TimeSpan.FromSeconds(30));

        decision.Status.Should().Be(OsUpdateStatus.UpdateAvailable);
        decision.Installed!.ToString().Should().Be("1.1.49");
        decision.Available!.ToString().Should().Be("1.1.50");
    }

    [Fact]
    public async Task OfflineOrAServerErrorNeverBecomesAnError()
    {
        var stick = MakeStick("1.1.49");

        var noAnswer = await OsUpdateCheck.CheckAsync(stick, _ => Task.FromResult<PublishedRelease?>(null), null, TimeSpan.FromSeconds(30));
        var failed = await OsUpdateCheck.CheckAsync(stick, _ => throw new HttpRequestException("no route to host"), null, TimeSpan.FromSeconds(30));
        var hung = await OsUpdateCheck.CheckAsync(stick, _ => new TaskCompletionSource<PublishedRelease?>().Task, null, TimeSpan.FromMilliseconds(50));
        var noStick = await OsUpdateCheck.CheckAsync(Path.Combine(_temp, "missing"), _ => Task.FromResult<PublishedRelease?>(Server("1.1.50", ServerSha)), null, TimeSpan.FromSeconds(30));

        noAnswer.Status.Should().Be(OsUpdateStatus.CannotCheck);
        failed.Status.Should().Be(OsUpdateStatus.CannotCheck);
        hung.Status.Should().Be(OsUpdateStatus.CannotCheck);
        noStick.Status.Should().Be(OsUpdateStatus.CannotCheck);
    }
}
