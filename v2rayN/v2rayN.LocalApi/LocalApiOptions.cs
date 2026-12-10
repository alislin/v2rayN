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

    /// <summary>宿主标识，随 status.host 返回（"gui" / "daemon"，cli-fork-spec §11）。</summary>
    public string HostKind { get; init; } = "gui";

    /// <summary>daemon 宿主注册的优雅停机回调；null = 不支持 daemon.stop（GUI 宿主默认）。
    /// 回调实现必须保证 daemon.stop 响应先写回客户端，再触发实际停机。</summary>
    public Func<Task>? ShutdownRequested { get; init; }
}
