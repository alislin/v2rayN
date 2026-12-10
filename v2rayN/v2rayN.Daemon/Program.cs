namespace v2rayN.Daemon;

/// <summary>
/// Headless daemon entry (cli-fork-spec §11): boots ServiceLib without UI, takes over the
/// same guiConfigs the GUI uses, keeps the proxy core and the Local API alive while no user
/// is logged on, and hands back to the GUI via `v2rayn-cli daemon handoff` at logon.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // ---- 契约 1: --data-dir（可选）/ --auto-run / --help ----
        string? dataDir = null;
        var autoRun = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    PrintHelp();
                    return 0;
                case "--data-dir" when i + 1 < args.Length:
                    dataDir = args[++i];
                    break;
                case "--auto-run":
                    autoRun = true;
                    break;
                default:
                    Console.Error.WriteLine($"error: unknown argument: {args[i]}");
                    PrintHelp();
                    return 1;
            }
        }

        // ---- 契约 3: --data-dir is experimental in v1 ----
        // ServiceLib paths come from Utils.StartupPath (exe base directory); the portable
        // layout shares guiConfigs with zero mechanism. An explicit data dir only moves the
        // process working directory — enough for discovery-file resolution, nothing more.
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                Directory.SetCurrentDirectory(Path.GetFullPath(dataDir));
                DaemonRuntime.Warn("--data-dir is experimental in v1 (installed layout preview); " +
                                   "portable layout ignores it. Working directory set to " + dataDir);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("error: --data-dir unusable: " + ex.Message);
                return 1;
            }
        }

        // ---- M4: exclusive daemon.lock BEFORE any ServiceLib call (TOCTOU guard) ----
        var runtime = new DaemonRuntime();
        if (!runtime.TryAcquireStartupLock())
        {
            Console.Error.WriteLine(
                "another v2rayN daemon holds guiConfigs/daemon.lock (or the file is not writable) - refusing to start");
            return 3;
        }

        // ---- 契约 2: single-instance mutual exclusion over the discovery file ----
        // M1: a live PID only counts when it belongs to a known v2rayN host (PID reuse guard).
        if (!AcquireExclusiveHost())
        {
            runtime.ReleaseStartupLock();
            return 3;
        }

        // ---- 契约 15–16: signal lifecycle, idempotent shutdown ----
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _ = runtime.RequestShutdownAsync("ctrl+c", exitProcess: true);
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            // Safety net: cleanup only — never call Environment.Exit from inside ProcessExit.
            runtime.OnProcessExitAsync().GetAwaiter().GetResult();
        };

        // ---- 契约 4–12: ServiceLib boot chain ----
        if (!await runtime.InitializeAsync())
        {
            runtime.ReleaseStartupLock();
            return 1;
        }

        // ---- 契约 13: Local API with daemon host identity ----
        LocalApiHost.Start(new LocalApiOptions
        {
            HostKind = "daemon",
            ShutdownRequested = runtime.OnShutdownRequestedAsync
        });
        if (LocalApiHost.BoundPort == 0)
        {
            DaemonRuntime.Log("ERROR: Local API failed to start");
            await runtime.RequestShutdownAsync("localapi-failed", exitProcess: false);
            return 1;
        }
        DaemonRuntime.Log($"daemon ready: api 127.0.0.1:{LocalApiHost.BoundPort}, pid {Environment.ProcessId}");

        // ---- 契约 14: --auto-run fires the auto-switch orchestration via a local self-call ----
        if (autoRun)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                    await runtime.TryAutoRunAsync();
                }
                catch (Exception ex)
                {
                    Logging.SaveLog("Daemon.AutoRun", ex);
                }
            });
        }

        // Park until a shutdown signal exits the process.
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    /// <summary>
    /// A live discovery file (GUI or daemon running) means another host owns guiConfigs:
    /// print its info and refuse to start. A stale file means the previous host died —
    /// clean up possibly orphaned core processes, then take over (闭环 2/4).
    /// </summary>
    private static bool AcquireExclusiveHost()
    {
        var discoveryPath = LocalApiDiscovery.FindDiscoveryFile(null);
        if (discoveryPath is null)
        {
            return true;
        }

        var info = LocalApiDiscovery.TryLoad(discoveryPath);
        var pidAlive = info is not null
            && LocalApiDiscovery.IsPidAlive(info.Pid)
            && DaemonProbes.IsKnownHostProcess(info.Pid);
        if (DaemonProbes.LiveHostPresent(discoveryFileExists: true, pidAlive: pidAlive))
        {
            var started = info!.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            Console.Error.WriteLine(
                $"another v2rayN host is running (pid {info.Pid}, api 127.0.0.1:{info.Port}, started {started}); " +
                "daemon refuses to start");
            return false;
        }

        DaemonRuntime.Warn($"stale discovery file (pid {info?.Pid} dead): taking over");
        DaemonRuntime.CleanupOrphanCores();
        return true;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
        v2rayN.Daemon - headless v2rayN host for unattended operation

        usage:
          v2rayN.Daemon.exe [--data-dir <dir>] [--auto-run] [--help]

        options:
          --data-dir <dir>  experimental (v1): set the process working directory.
                            Portable layout needs no flag: guiConfigs live next to the exe.
          --auto-run        run the auto-switch orchestration (auto.run) ~10s after startup
          --help            show this help

        notes:
          Refuses to start (exit 3) while another host - GUI or daemon - owns this
          guiConfigs tree. The GUI takes back control via: v2rayn-cli daemon handoff
        """);
    }
}
