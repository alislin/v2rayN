namespace v2rayN.Daemon;

/// <summary>
/// Daemon boot and shutdown orchestration (cli-fork-spec §11). Boot chain mirrors
/// v2rayN.WebAPI's V2rayRuntime.InitializeAsync through public ServiceLib APIs only (R2):
/// InitApp → WindowDialog → InitComponents → builtin DNS/routing → ProfileEx/CertPem →
/// CoreManager → core start (best effort) → sysproxy (best effort) → update tasks → Local API.
/// Shutdown is idempotent and lock-guarded: signals (Ctrl+C / ProcessExit / daemon.stop)
/// may fire repeatedly, the sequence runs exactly once.
/// </summary>
public sealed class DaemonRuntime
{
    private const string Tag = "Daemon";

    /// <summary>Grace period between accepting daemon.stop and tearing down, so the
    /// response frame is guaranteed flushed to the client first (spec §11 行为规格).</summary>
    private const int StopCallbackDelayMs = 1200;

    private readonly SemaphoreSlim _shutdownLock = new(1, 1);
    private readonly DaemonLock _daemonLock = new();
    private int _shutdownStarted;
    private int _shutdownCompleted;

    /// <summary>M4: exclusive daemon.lock before any ServiceLib call (TOCTOU guard).</summary>
    public bool TryAcquireStartupLock() => _daemonLock.TryAcquire();

    public void ReleaseStartupLock() => _daemonLock.Release();

    // ---- boot (契约 §4 引导链 4–12) ----

    public async Task<bool> InitializeAsync()
    {
        Log("initializing ServiceLib (headless)…");
        if (!AppManager.Instance.InitApp())
        {
            Log("ERROR: InitApp failed (config load)");
            return false;
        }

        AppManager.Instance.WindowDialog = new HeadlessWindowDialog();
        if (!AppManager.Instance.InitComponents())
        {
            Log("ERROR: InitComponents failed");
            return false;
        }

        // F1: capture Config only AFTER InitApp/InitComponents — the getter lazily creates
        // a default instance; capturing it earlier would leave managers holding a stale
        // default Config that InitApp's real (deserialized) config then replaces.
        var config = ConfigTextHandler.Config;

        await ConfigDbHandler.InitBuiltinDNS();
        await ConfigDbHandler.InitBuiltinRouting();

        await ProfileExManager.Instance.Init();
        await CertPemManager.Instance.Init(config);
        await CoreManager.Instance.Init(config, OnCoreMessage);

        // Core start is best effort: the Local API must stay reachable even without a
        // working node so the situation can be diagnosed remotely (spec §11).
        await StartCoreAsync();

        // No user session in the boot window: sysproxy is expected to fail; log and go on.
        try
        {
            await SysProxyHandler.UpdateSysProxy(config, false);
        }
        catch (Exception ex)
        {
            Warn($"sysproxy update failed (expected without a user session): {ex.Message}");
            Logging.SaveLog(Tag, ex);
        }

        TaskManager.Instance.RegUpdateTask(config, OnTaskMessage);
        Log("ServiceLib initialized");
        return true;
    }

    private async Task StartCoreAsync()
    {
        try
        {
            var node = await ConfigTextHandler.GetDefaultServer();
            if (node is null)
            {
                Warn("no default server configured; core not started (API stays up)");
                return;
            }

            var built = await CoreConfigContextBuilder.BuildAll(ConfigTextHandler.Config, node);
            await CoreManager.Instance.LoadCore(built.MainResult.Context, built.PreSocksResult?.Context);
            Log($"core started: {node.Remarks}");
        }
        catch (Exception ex)
        {
            Warn($"core start failed (API stays up): {ex.Message}");
            Logging.SaveLog(Tag, ex);
        }
    }

    // ---- LocalApiOptions.ShutdownRequested (daemon.stop 回调：只发信号，先回响应再停机) ----

    public Task OnShutdownRequestedAsync()
    {
        Log("daemon.stop accepted: scheduling graceful shutdown");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StopCallbackDelayMs);
                await RequestShutdownAsync("daemon.stop", exitProcess: true);
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
            }
        });
        return Task.CompletedTask;
    }

    // ---- shutdown (契约 §4 引导链 15–16：幂等 + 信号重复只执行一次) ----

    public async Task RequestShutdownAsync(string reason, bool exitProcess)
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
        {
            return;
        }

        Log($"shutdown requested ({reason})");
        await _shutdownLock.WaitAsync();
        try
        {
            try
            {
                await CoreManager.Instance.CoreStop();
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
            }
            try
            {
                await ConfigTextHandler.SaveConfig();
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
            }
            try
            {
                await ProfileExManager.Instance.SaveTo();
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
            }

            LocalApiHost.Stop();
            Log("shutdown complete");
        }
        finally
        {
            Interlocked.Exchange(ref _shutdownCompleted, 1);
            _shutdownLock.Release();
        }

        // M4: the lock file is deleted as the very last shutdown step (after the discovery
        // file is gone), so an overlapping start can never see "no daemon" too early.
        ReleaseStartupLock();

        if (exitProcess)
        {
            Environment.Exit(0);
        }
    }

    /// <summary>ProcessExit safety net: cleanup only, never re-enter Environment.Exit.</summary>
    public Task OnProcessExitAsync() => RequestShutdownAsync("process-exit", exitProcess: false);

    // ---- orphan core cleanup (闭环 4) ----

    /// <summary>
    /// Mutual exclusion found a stale discovery file (owner PID dead) — a crashed host may
    /// have left proxy core processes behind. Kill only processes whose image sits inside
    /// this host's bin directory (DaemonProbes rule); anything else is not provably ours.
    /// </summary>
    public static void CleanupOrphanCores()
    {
        var binRoot = Path.Combine(AppContext.BaseDirectory, "bin");
        if (!Directory.Exists(binRoot))
        {
            return;
        }

        foreach (var process in Process.GetProcesses())
        {
            string? name = null;
            string? imagePath = null;
            try
            {
                name = process.ProcessName;
                imagePath = process.MainModule?.FileName;
            }
            catch
            {
                // System processes deny module access; they are not cores anyway.
            }

            if (!DaemonProbes.ShouldKillOrphanCore(name, imagePath, binRoot))
            {
                continue;
            }

            Warn($"orphan core cleanup: killing {name} (pid {process.Id}, path under bin)");
            Logging.SaveLog($"{Tag}: orphan core cleanup kills pid {process.Id} ({name})");
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                Logging.SaveLog(Tag, ex);
            }
        }
    }

    // ---- --auto-run self-call (契约 §4 引导链 14：本地 TCP 自调 auto.run，失败只记日志) ----

    public async Task TryAutoRunAsync()
    {
        try
        {
            var discoveryPath = Utils.GetConfigPath(LocalApiDiscovery.FileName);
            var info = LocalApiDiscovery.TryLoad(discoveryPath);
            if (info is null)
            {
                Warn("auto.run skipped: discovery file unreadable");
                return;
            }

            var request = new CliRequest
            {
                V = CliCommands.Version,
                Token = info.Token,
                Cmd = CliCommands.AutoRun,
                Params = CliProtocolJson.SerializeToElement(new { })
            };

            var response = await SendRequestAsync(info, request, timeoutSeconds: 330);
            if (response is { Ok: true } ok)
            {
                var switched = ok.Data is { } d && d.TryGetProperty("switched", out var sw) && sw.GetBoolean();
                Log($"auto.run finished (switched={switched.ToString().ToLowerInvariant()})");
            }
            else
            {
                Warn($"auto.run failed: code {response?.Code} {response?.Msg}");
            }
        }
        catch (Exception ex)
        {
            Warn($"auto.run skipped: {ex.Message}");
            Logging.SaveLog(Tag, ex);
        }
    }

    private static async Task<CliResponse?> SendRequestAsync(LocalApiDiscoveryInfo info, CliRequest request, int timeoutSeconds)
    {
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, info.Port, CancellationToken.None);
        await using var stream = client.GetStream();
        await CliFrame.WriteFrameAsync(stream, request);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var body = await CliFrame.ReadFrameAsync(stream, cts.Token);
        return body is null ? null : System.Text.Json.JsonSerializer.Deserialize<CliResponse>(body, CliProtocolJson.Options);
    }

    // ---- ServiceLib event sinks ----

    private static Task OnCoreMessage(bool before, string message)
    {
        Log($"core: {message}");
        return Task.CompletedTask;
    }

    private static Task OnTaskMessage(bool notify, string message)
    {
        Log($"task: {message}");
        return Task.CompletedTask;
    }

    // ---- logging (契约：Logging.SaveLog("Daemon", ex) + Console 时间戳行) ----

    internal static void Log(string message)
    {
        Console.WriteLine($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [daemon] {message}");
        Logging.SaveLog($"{Tag}: {message}");
    }

    internal static void Warn(string message)
    {
        Console.WriteLine($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [daemon] WARN: {message}");
        Logging.SaveLog($"{Tag}: WARN: {message}");
    }
}
