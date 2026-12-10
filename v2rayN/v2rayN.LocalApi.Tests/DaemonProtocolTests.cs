using System.Text.Json;
using v2rayN.CliProtocol;

namespace v2rayN.LocalApi.Tests;

/// <summary>
/// v3 daemon additions (cli-fork-spec §11): DaemonStopData serialization, the daemon.stop
/// envelope round-trip, and the pure DaemonProbes decisions (mutual exclusion + orphan
/// core kill rule). No network, no GUI, no ServiceLib state.
/// </summary>
public class DaemonProtocolTests
{
    [Test]
    public async Task DaemonStopData_UsesSnakeCaseKey()
    {
        var json = JsonSerializer.Serialize(new DaemonStopData { Accepted = true }, CliProtocolJson.Options);

        await Assert.That(json).Contains("\"accepted\":true");
    }

    [Test]
    public async Task DaemonStopData_RoundTrips()
    {
        var json = """{"accepted":true}""";
        var data = JsonSerializer.Deserialize<DaemonStopData>(json, CliProtocolJson.Options);

        await Assert.That(data).IsNotNull();
        await Assert.That(data!.Accepted).IsTrue();
    }

    [Test]
    public async Task DaemonStopRequest_EnvelopeRoundTrips()
    {
        var request = new CliRequest
        {
            V = CliCommands.Version,
            Token = "t",
            Cmd = CliCommands.DaemonStop
        };
        var json = JsonSerializer.Serialize(request, CliProtocolJson.Options);
        var back = JsonSerializer.Deserialize<CliRequest>(json, CliProtocolJson.Options);

        await Assert.That(back).IsNotNull();
        await Assert.That(back!.Cmd).IsEqualTo("daemon.stop");
        await Assert.That(back.Params).IsNull();
    }

    [Test]
    public async Task LiveHostPresent_RequiresFileAndLivePid()
    {
        await Assert.That(DaemonProbes.LiveHostPresent(discoveryFileExists: true, pidAlive: true)).IsTrue();

        // Stale file (previous host crashed) or no file: no live host, daemon may start.
        await Assert.That(DaemonProbes.LiveHostPresent(discoveryFileExists: true, pidAlive: false)).IsFalse();
        await Assert.That(DaemonProbes.LiveHostPresent(discoveryFileExists: false, pidAlive: true)).IsFalse();
        await Assert.That(DaemonProbes.LiveHostPresent(discoveryFileExists: false, pidAlive: false)).IsFalse();
    }

    [Test]
    public async Task ShouldKillOrphanCore_OnlyInsideBinDirectory()
    {
        const string binRoot = @"C:\v2rayN\bin";
        const string inside = @"C:\v2rayN\bin\xray\xray.exe";
        const string outside = @"C:\other\xray.exe";

        await Assert.That(DaemonProbes.ShouldKillOrphanCore("xray", inside, binRoot)).IsTrue();
        await Assert.That(DaemonProbes.ShouldKillOrphanCore("XRAY.EXE", inside, binRoot)).IsTrue();
        await Assert.That(DaemonProbes.ShouldKillOrphanCore("sing-box", @"C:\v2rayN\bin\sing_box\sing-box.exe", binRoot)).IsTrue();

        // Not provably ours → never kill.
        await Assert.That(DaemonProbes.ShouldKillOrphanCore("xray", outside, binRoot)).IsFalse();
        await Assert.That(DaemonProbes.ShouldKillOrphanCore("notepad", inside, binRoot)).IsFalse();
        await Assert.That(DaemonProbes.ShouldKillOrphanCore(null, inside, binRoot)).IsFalse();
        await Assert.That(DaemonProbes.ShouldKillOrphanCore("xray", null, binRoot)).IsFalse();
        await Assert.That(DaemonProbes.ShouldKillOrphanCore("xray", inside, null)).IsFalse();
        await Assert.That(DaemonProbes.ShouldKillOrphanCore("xray", inside, "")).IsFalse();
    }
}
