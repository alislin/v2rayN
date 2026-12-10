namespace v2rayN.LocalApi;

/// <summary>
/// Write-command serialization (spec §5). Two independent locks because sub.update may hold
/// its slot for up to 120s — sharing the main gate would starve fast writes (the GUI runs
/// subscription updates concurrently with node switching, so the API is no stricter).
/// </summary>
public sealed class LocalMutationGate
{
    /// <summary>Fast writes (node.select / route.set). Queue up to GateTimeoutSeconds → 1004.</summary>
    public SemaphoreSlim MainGate { get; } = new(1, 1);

    /// <summary>sub.update only. Single slot; busy → 2002 immediately (Wait(0)).</summary>
    public SemaphoreSlim SubUpdateGate { get; } = new(1, 1);

    /// <summary>auto.run only. Single slot; busy → 2003 immediately (Wait(0)). (cli-fork-spec §6)</summary>
    public SemaphoreSlim AutoRunGate { get; } = new(1, 1);
}
