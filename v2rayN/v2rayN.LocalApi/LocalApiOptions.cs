namespace v2rayN.LocalApi;

/// <summary>
/// Host-provided settings for the embedded Local API server (spec §5, §8).
/// </summary>
public sealed class LocalApiOptions
{
    /// <summary>
    /// Host-injected delegate that runs the given async work on the UI thread and
    /// propagates its result/exception (WPF Dispatcher / Avalonia Dispatcher).
    /// Required for refresh calls touching ViewModel Reactive state; unused in phase 1.
    /// </summary>
    public Func<Func<Task>, Task>? RunOnUiThread { get; init; }

    /// <summary>Main write Gate queue timeout; excess → 1004 busy (spec §4, §5). Phase 2.</summary>
    public int GateTimeoutSeconds { get; init; } = 15;

    /// <summary>sysproxy.set state echo confirm timeout; excess → 3004 (spec §3 R4). Phase 2.</summary>
    public int SysProxyConfirmTimeoutSeconds { get; init; } = 5;
}
