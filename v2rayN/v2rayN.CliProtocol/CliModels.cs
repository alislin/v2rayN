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
