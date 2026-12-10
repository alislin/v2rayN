namespace v2rayN.CliProtocol;

/// <summary>Per-subscription outcome inside sub.update's data.results (spec §3 R1).</summary>
public sealed record SubUpdateResultItem
{
    public string SubId { get; init; } = string.Empty;
    public string Remarks { get; init; } = string.Empty;
    public bool Ok { get; init; }
    public int NodeCount { get; init; }
    public int BeforeCount { get; init; }
    public string Msg { get; init; } = string.Empty;
}

/// <summary>sub.update data payload: {results:[...]} (spec §3 R1).</summary>
public sealed record SubUpdateData
{
    public List<SubUpdateResultItem> Results { get; init; } = [];
}

/// <summary>Probe target configured in guiConfigs/cliauto.json (cli-fork-spec §5).</summary>
public sealed record ProbeTargetItem
{
    public string Id { get; init; } = string.Empty;
    public string Remarks { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public int TimeoutMs { get; init; } = 5000;
    public bool IsDefault { get; init; }
}

/// <summary>probe.list data payload.</summary>
public sealed record ProbeListData
{
    public List<ProbeTargetItem> Targets { get; init; } = [];
}

/// <summary>probe.test data payload.</summary>
public sealed record ProbeTestData
{
    public bool Ok { get; init; }
    public string Url { get; init; } = string.Empty;
    public int DelayMs { get; init; }
    public int? HttpStatus { get; init; }
    public long CheckedAt { get; init; }
    public string? Error { get; init; }
}

/// <summary>auto.show / auto.set data payload (cli-fork-spec §5).</summary>
public sealed record AutoSwitchConfigData
{
    public string? DefaultTargetId { get; init; }
    public int TopCount { get; init; } = 3;
    public List<string> PreferFilters { get; init; } = [];
    public bool UpdateSubFirst { get; init; } = true;
    public bool UseProxyForUpdate { get; init; }
}

/// <summary>Per-node candidate row inside auto.run data.candidates.</summary>
public sealed record AutoRunCandidateItem
{
    public string IndexId { get; init; } = string.Empty;
    public string Remarks { get; init; } = string.Empty;
    public int DelayMs { get; init; }
    public bool Prefer { get; init; }
}

/// <summary>auto.run data payload (cli-fork-spec §4.3). Protocol-level ok is always true;
/// business outcome is switched / current_probe.ok.</summary>
public sealed record AutoRunData
{
    public bool Switched { get; init; }
    public SubUpdateData? SubUpdate { get; init; }
    public ProbeTestData? CurrentProbe { get; init; }
    public RealpingSummary? Realping { get; init; }
    public List<AutoRunCandidateItem> Candidates { get; init; } = [];
    public AutoRunCandidateItem? Verified { get; init; }
    public AutoRunCandidateItem? FromNode { get; init; }
    public string? Error { get; init; }
}

/// <summary>Realping batch summary inside auto.run data.</summary>
public sealed record RealpingSummary
{
    public int Tested { get; init; }
    public int Reachable { get; init; }
}

/// <summary>daemon.stop data payload (cli-fork-spec §11): graceful shutdown accepted.
/// GUI hosts do not register a shutdown callback and answer 5000/not_supported instead.</summary>
public sealed record DaemonStopData
{
    public bool Accepted { get; init; }
}
