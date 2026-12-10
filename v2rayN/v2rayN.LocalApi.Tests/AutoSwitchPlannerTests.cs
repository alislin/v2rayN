namespace v2rayN.LocalApi.Tests;

/// <summary>
/// AutoSwitchPlanner unit tests (cli-fork-spec §7): exclusion, delay ordering, preference
/// weighting, top-N cutoff, and stable total ordering. Pure functions, no I/O.
/// </summary>
public class AutoSwitchPlannerTests
{
    private static List<PlannerNode> Nodes() =>
    [
        new() { IndexId = "a", Remarks = "香港 01", DelayMs = 120, ConfigType = "VMess" },
        new() { IndexId = "b", Remarks = "台湾 01", DelayMs = 80, ConfigType = "VLESS" },
        new() { IndexId = "c", Remarks = "美国 01", DelayMs = 200, ConfigType = "Shadowsocks" },
        new() { IndexId = "d", Remarks = "日本-preferred", DelayMs = 300, ConfigType = "Trojan" },
        new() { IndexId = "e", Remarks = "新加坡 01", DelayMs = -1, ConfigType = "VMess" },   // unreachable
        new() { IndexId = "f", Remarks = "custom node", DelayMs = 50, ConfigType = "custom" }, // excluded by type
        new() { IndexId = "cur", Remarks = "当前节点", DelayMs = 90, ConfigType = "VMess" }
    ];

    [Test]
    public async Task ExcludesCurrentAndCustomAndUnreachable()
    {
        var candidates = AutoSwitchPlanner.SelectCandidates(Nodes(), "cur", [], 10);

        await Assert.That(candidates.Select(t => t.IndexId)).DoesNotContain("cur");
        await Assert.That(candidates.Select(t => t.IndexId)).DoesNotContain("f");
        await Assert.That(candidates.Select(t => t.IndexId)).DoesNotContain("e");
        await Assert.That(candidates.Count).IsEqualTo(4);
    }

    [Test]
    public async Task OrdersByDelayAscending()
    {
        var candidates = AutoSwitchPlanner.SelectCandidates(Nodes(), "cur", [], 10);

        await Assert.That(candidates[0].IndexId).IsEqualTo("b");   // 80ms
        await Assert.That(candidates[1].IndexId).IsEqualTo("a");   // 120ms
        await Assert.That(candidates[2].IndexId).IsEqualTo("c");   // 200ms
        await Assert.That(candidates[3].IndexId).IsEqualTo("d");   // 300ms
    }

    [Test]
    public async Task PreferFiltersSortFirstEvenWithWorseDelay()
    {
        var candidates = AutoSwitchPlanner.SelectCandidates(Nodes(), "cur", ["preferred"], 10);

        await Assert.That(candidates[0].IndexId).IsEqualTo("d");
        await Assert.That(candidates[0].Prefer).IsTrue();
        // Remaining rows stay delay-ordered.
        await Assert.That(candidates[1].IndexId).IsEqualTo("b");
    }

    [Test]
    public async Task PreferMatchIsCaseInsensitive()
    {
        var candidates = AutoSwitchPlanner.SelectCandidates(Nodes(), "cur", ["PREFERRED"], 10);

        await Assert.That(candidates[0].IndexId).IsEqualTo("d");
    }

    [Test]
    public async Task TopCountCutsResult()
    {
        var candidates = AutoSwitchPlanner.SelectCandidates(Nodes(), "cur", [], 2);

        await Assert.That(candidates.Count).IsEqualTo(2);
        await Assert.That(candidates[0].IndexId).IsEqualTo("b");
        await Assert.That(candidates[1].IndexId).IsEqualTo("a");
    }

    [Test]
    public async Task EmptyInputOrInvalidTopReturnsEmpty()
    {
        await Assert.That(AutoSwitchPlanner.SelectCandidates([], "cur", [], 3)).IsEmpty();
        await Assert.That(AutoSwitchPlanner.SelectCandidates(Nodes(), "cur", [], 0)).IsEmpty();
    }

    [Test]
    public async Task MultiplePreferFiltersMatchAnyKeyword()
    {
        var candidates = AutoSwitchPlanner.SelectCandidates(Nodes(), "cur", ["香港", "日本"], 10);

        await Assert.That(candidates[0].IndexId).IsEqualTo("a");
        await Assert.That(candidates[1].IndexId).IsEqualTo("d");
        await Assert.That(candidates[0].Prefer).IsTrue();
        await Assert.That(candidates[1].Prefer).IsTrue();
        await Assert.That(candidates[2].Prefer).IsFalse();
    }
}
