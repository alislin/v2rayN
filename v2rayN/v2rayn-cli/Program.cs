namespace v2rayn.cli;

/// <summary>
/// CLI exit codes (spec §4 / §7): 0 ok, 1 error, 2 usage, 3 GUI not running,
/// 4 timeout/busy, 5 target missing or ambiguous.
/// </summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int Usage = 2;
    public const int GuiNotRunning = 3;
    public const int Timeout = 4;
    public const int TargetProblem = 5;
}

public static class Program
{
    private const int DefaultConnectTimeoutMs = 2000;
    private const int DefaultTimeoutSeconds = 20;
    private const int SubUpdateTimeoutSeconds = 150;
    private const int ProbeTestTimeoutSeconds = 30;
    private const int AutoRunTimeoutSeconds = 330;

    // daemon lifecycle (cli-fork-spec §11)
    private const string BootTaskName = "v2rayN-Daemon-Boot";
    private const string HandoffTaskName = "v2rayN-Daemon-Handoff";
    private const int DefaultWakeTimeoutSeconds = 60;
    private const int HandoffStopTimeoutSeconds = 15;

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return ExitCodes.Error;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h") || args.Length == 0)
        {
            PrintHelp();
            return args.Length == 0 ? ExitCodes.Usage : ExitCodes.Ok;
        }

        // Global options.
        string? configPath = null;
        var json = false;
        int? timeoutSeconds = null;
        string? wakeTarget = null;
        int? wakeTimeoutSeconds = null;
        var positional = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json":
                    json = true;
                    break;
                case "--config":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("error: --config requires a path");
                        return ExitCodes.Usage;
                    }
                    configPath = args[++i];
                    break;
                case "--timeout":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var t) || t <= 0)
                    {
                        Console.Error.WriteLine("error: --timeout requires a positive integer (seconds)");
                        return ExitCodes.Usage;
                    }
                    timeoutSeconds = t;
                    break;
                case "--wake":
                    wakeTarget = "gui";
                    break;
                case "--wake-daemon":
                    wakeTarget = "daemon";
                    break;
                case "--wake-timeout":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var wt) || wt <= 0)
                    {
                        Console.Error.WriteLine("error: --wake-timeout requires a positive integer (seconds)");
                        return ExitCodes.Usage;
                    }
                    wakeTimeoutSeconds = wt;
                    break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (args.Contains("--wake") && args.Contains("--wake-daemon"))
        {
            Console.Error.WriteLine("error: --wake and --wake-daemon are mutually exclusive");
            return ExitCodes.Usage;
        }

        if (positional.Count == 0)
        {
            PrintHelp();
            return ExitCodes.Usage;
        }

        // daemon enable/disable/status/handoff are local lifecycle commands: they never
        // round-trip through the Local API (cli-fork-spec §11).
        if (positional[0] == "daemon")
        {
            return await RunDaemonAsync(positional, json);
        }

        // path add/show and auto schedule enable/disable/status are local commands too:
        // no API round-trip, no running host required (cli-fork-spec §4.5).
        if (positional[0] == "path")
        {
            return RunPath(positional);
        }
        if (positional[0] == "auto" && positional.Count > 1 && positional[1] == "schedule")
        {
            return RunAutoSchedule(positional, json);
        }

        // Parse command → (cmd, params, timeoutSeconds default).
        var parsed = ParseCommand(positional);
        if (parsed is null)
        {
            Console.Error.WriteLine("error: unknown or incomplete command: " + string.Join(' ', positional));
            PrintUsageExamples(positional[0]);
            return ExitCodes.Usage;
        }
        var (cmd, parameters, defaultTimeout) = parsed.Value;
        var effectiveTimeout = timeoutSeconds ?? defaultTimeout;

        // Discovery (spec §2): explicit → exe dir → cwd → %LOCALAPPDATA%; dead pid counts as not running.
        // Hints (stderr) are only appended when no --wake flag is about to fix the situation.
        var discoveryFile = LocalApiDiscovery.FindDiscoveryFile(configPath);
        var info = discoveryFile is null ? null : LocalApiDiscovery.TryLoad(discoveryFile);
        if (info is not null && !LocalApiDiscovery.IsPidAlive(info.Pid))
        {
            Console.Error.WriteLine($"v2rayN GUI is not running (pid {info.Pid} is dead)");
            if (wakeTarget is null)
            {
                PrintHints(
                    "the discovery file is stale: the host exited without cleaning it up",
                    "re-run with --wake to start a new host",
                    "or delete the stale file (" + discoveryFile + ") and start v2rayN manually");
            }
            info = null;
        }
        else if (info is null)
        {
            Console.Error.WriteLine(discoveryFile is null
                ? "v2rayN GUI is not running (discovery file not found)"
                : "v2rayN GUI is not running (discovery file unreadable: " + discoveryFile + ")");
            if (wakeTarget is null)
            {
                if (discoveryFile is null)
                {
                    PrintNotFoundHints(configPath is not null);
                }
                else
                {
                    PrintHints(
                        "the discovery file may be corrupt or half-written; delete it and restart the host",
                        "re-run with --wake to start a fresh host");
                }
            }
        }

        // --wake / --wake-daemon (cli-fork-spec §11): no live host → launch one and wait
        // for readiness (discovery file back + TCP ping). No matching exe → exit 3.
        if (info is null && wakeTarget is not null)
        {
            info = await WakeHostAsync(wakeTarget, wakeTimeoutSeconds ?? DefaultWakeTimeoutSeconds, configPath);
            if (info is null)
            {
                return ExitCodes.GuiNotRunning;
            }
        }
        else if (info is null)
        {
            return ExitCodes.GuiNotRunning;
        }

        // Request/response over the framed protocol (spec §1).
        CliResponse? response;
        try
        {
            response = await SendRequestAsync(info, cmd, parameters, effectiveTimeout);
        }
        catch (ResponseTimeoutException)
        {
            Console.Error.WriteLine("timed out waiting for response (use --timeout to raise it)");
            PrintHints(
                "the default cap is already generous (sub.update 150s, auto.run 330s, others 20-30s)",
                "still timing out usually means the host is stuck - check the GUI window");
            return ExitCodes.Timeout;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            Console.Error.WriteLine("v2rayN GUI is not running (connection failed: " + ex.Message + ")");
            PrintHints(
                "the host may be starting up or shutting down; wait a few seconds and retry",
                "if it keeps failing, restart the host");
            return ExitCodes.GuiNotRunning;
        }

        if (response is null)
        {
            Console.Error.WriteLine("v2rayN GUI is not running (connection closed without response)");
            PrintHints(
                "the host exited while handling the request; check whether the GUI/daemon is still alive",
                "retry, and restart the host if this keeps happening");
            return ExitCodes.GuiNotRunning;
        }

        if (json)
        {
            PrintJson(response);
        }
        else
        {
            PrintHuman(cmd, response);
        }

        var exitCode = MapExitCode(response.Code);
        if (exitCode == ExitCodes.Ok)
        {
            // Business-level failure inside an ok protocol response (cli-fork-spec §4.4):
            // probe.test unreachable / auto.run could not land on a working node → exit 1.
            if (cmd == CliCommands.ProbeTest && response.Data is { } pd
                && pd.TryGetProperty("ok", out var pok) && pok.ValueKind == JsonValueKind.False)
            {
                PrintHints(
                    "no target is reachable: check whether subscriptions need an update (sub update) or probe another target with --url",
                    "if basic connectivity itself is down, no node can pass - verify plain internet access first");
                return ExitCodes.Error;
            }
            if (cmd == CliCommands.AutoRun && response.Data is { } ad
                && !(ad.TryGetProperty("switched", out var switched) && switched.GetBoolean())
                && ad.TryGetProperty("current_probe", out var cp)
                && cp.TryGetProperty("ok", out var cpok) && cpok.ValueKind == JsonValueKind.False)
            {
                PrintHints(
                    "no candidate is reachable: check whether subscriptions need an update (sub update) or pick another target with --url",
                    "if basic connectivity itself is down, no node can pass - verify plain internet access first");
                return ExitCodes.Error;
            }
        }
        return exitCode;
    }

    /// <summary>
    /// The request reached the server but no response arrived within --timeout (spec §4/§7: exit 4).
    /// Distinct from connection-phase failures (exit 3) so the CLI can tell "GUI not running"
    /// from "busy / too slow".
    /// </summary>
    private sealed class ResponseTimeoutException : TimeoutException
    {
    }

    private static async Task<CliResponse?> SendRequestAsync(LocalApiDiscoveryInfo info, string cmd, JsonElement? parameters, int timeoutSeconds)
    {
        using var client = new TcpClient();
        using var connectCts = new CancellationTokenSource(DefaultConnectTimeoutMs);
        await client.ConnectAsync(IPAddress.Loopback, info.Port, connectCts.Token);
        client.NoDelay = true;
        await using var stream = client.GetStream();

        var request = new CliRequest { V = CliCommands.Version, Token = info.Token, Cmd = cmd, Params = parameters };
        await CliFrame.WriteFrameAsync(stream, request);

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        byte[]? body;
        try
        {
            body = await CliFrame.ReadFrameAsync(stream, readCts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new ResponseTimeoutException();
        }
        if (body is null)
        {
            return null;
        }
        return JsonSerializer.Deserialize<CliResponse>(body, CliProtocolJson.Options);
    }

    /// <summary>SendRequestAsync with every failure collapsed to null (TCP ping / best-effort probes).</summary>
    private static async Task<CliResponse?> TrySendAsync(LocalApiDiscoveryInfo info, string cmd, int timeoutSeconds)
    {
        try
        {
            return await SendRequestAsync(info, cmd, null, timeoutSeconds);
        }
        catch
        {
            return null;
        }
    }

    // ---- daemon lifecycle (cli-fork-spec §11): local commands, no API round-trip ----

    private static Task<int> RunDaemonAsync(List<string> tokens, bool json)
    {
        var noun = tokens.Count > 1 ? tokens[1] : null;
        switch (noun)
        {
            case "enable":
                return Task.FromResult(DaemonEnable());
            case "disable":
                return Task.FromResult(DaemonDisable());
            case "status":
                return DaemonStatusAsync(json);
            case "handoff":
                return DaemonHandoffAsync();
            default:
                Console.Error.WriteLine("error: daemon requires one of: enable | disable | status | handoff");
                return Task.FromResult(ExitCodes.Usage);
        }
    }

    /// <summary>Register the boot (SYSTEM ONSTART) and handoff (ONLOGON) scheduled tasks. Admin required.</summary>
    private static int DaemonEnable()
    {
        if (!IsAdministrator())
        {
            Console.Error.WriteLine("error: daemon enable requires an elevated (administrator) prompt");
            PrintHints(
                "open the terminal as administrator and retry",
                "daemon enable registers boot/logon scheduled tasks and cannot proceed without elevation");
            return ExitCodes.Error;
        }

        var cliDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var daemonExe = Path.Combine(cliDir, "v2rayN.Daemon.exe");
        if (!File.Exists(daemonExe))
        {
            Console.Error.WriteLine("error: v2rayN.Daemon.exe not found next to v2rayn-cli.exe (" + daemonExe + ")");
            PrintHints(
                "the release package keeps all exes in one folder; redeploy it or copy v2rayn-cli.exe next to the host exe",
                "check exe presence with: v2rayn-cli daemon status");
            return ExitCodes.Error;
        }

        var cliExe = Environment.ProcessPath ?? Path.Combine(cliDir, "v2rayn-cli.exe");
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";

        var boot = RunProcessCapture("schtasks",
            "/Create", "/F", "/RU", "SYSTEM", "/SC", "ONSTART",
            "/TN", BootTaskName, "/TR", $"\"{daemonExe}\" --auto-run");
        Console.WriteLine($"{BootTaskName}: {(boot.ExitCode == 0 ? "registered" : "FAILED")}");
        if (boot.ExitCode != 0)
        {
            Console.WriteLine("  " + FirstLine(boot.Output));
        }

        var handoff = RunProcessCapture("schtasks",
            "/Create", "/F", "/SC", "ONLOGON", "/RU", user,
            "/TN", HandoffTaskName, "/TR", $"\"{cliExe}\" daemon handoff");
        Console.WriteLine($"{HandoffTaskName}: {(handoff.ExitCode == 0 ? "registered" : "FAILED")}");
        if (handoff.ExitCode != 0)
        {
            Console.WriteLine("  " + FirstLine(handoff.Output));
        }

        if (boot.ExitCode != 0 || handoff.ExitCode != 0)
        {
            return ExitCodes.Error;
        }

        Console.WriteLine();
        Console.WriteLine("hint: turn off the GUI's own auto-start; after logon the handoff task brings the GUI back.");
        return ExitCodes.Ok;
    }

    /// <summary>Delete both scheduled tasks; a missing task is not a failure (idempotent).
    /// M3: existence is decided by the /Query exit code — never by parsing localized output.</summary>
    private static int DaemonDisable()
    {
        var ok = true;
        foreach (var taskName in new[] { BootTaskName, HandoffTaskName })
        {
            if (RunProcessCapture("schtasks", "/Query", "/TN", taskName).ExitCode != 0)
            {
                Console.WriteLine($"{taskName}: not registered");
                continue;
            }

            var deleted = RunProcessCapture("schtasks", "/Delete", "/F", "/TN", taskName).ExitCode == 0;
            var gone = RunProcessCapture("schtasks", "/Query", "/TN", taskName).ExitCode != 0;
            var success = deleted && gone;
            ok &= success;
            Console.WriteLine($"{taskName}: {(success ? "deleted" : "FAILED")}");
            if (!success)
            {
                Console.WriteLine($"  delete exit ok: {deleted}, still queryable after delete: {gone}");
            }
        }
        return ok ? ExitCodes.Ok : ExitCodes.Error;
    }

    /// <summary>Local status: scheduled tasks + discovery-file host + exe presence. Human readable or --json.</summary>
    private static async Task<int> DaemonStatusAsync(bool json)
    {
        var cliDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var daemonExe = Path.Combine(cliDir, "v2rayN.Daemon.exe");
        var guiExe = Path.Combine(cliDir, "v2rayN.exe");

        var bootTask = RunProcessCapture("schtasks", "/Query", "/TN", BootTaskName).ExitCode == 0;
        var handoffTask = RunProcessCapture("schtasks", "/Query", "/TN", HandoffTaskName).ExitCode == 0;

        var discoveryFile = LocalApiDiscovery.FindDiscoveryFile(null);
        var info = discoveryFile is null ? null : LocalApiDiscovery.TryLoad(discoveryFile);
        var hostRunning = info is not null && LocalApiDiscovery.IsPidAlive(info.Pid);

        // status.host tells a GUI host from a daemon host (cli-fork-spec §11).
        string? hostKind = null;
        if (hostRunning)
        {
            var pong = await TrySendAsync(info!, CliCommands.Status, timeoutSeconds: 3);
            hostKind = pong?.Data is { } d && d.TryGetProperty("host", out var h) ? h.GetString() : null;
        }

        if (json)
        {
            var payload = new
            {
                boot_task = bootTask,
                handoff_task = handoffTask,
                host_running = hostRunning,
                host_kind = hostKind,
                host_pid = hostRunning ? info!.Pid : 0,
                api_port = hostRunning ? info!.Port : 0,
                daemon_exe_present = File.Exists(daemonExe),
                gui_exe_present = File.Exists(guiExe)
            };
            Console.WriteLine(JsonSerializer.Serialize(payload,
                new JsonSerializerOptions(CliProtocolJson.Options) { WriteIndented = true }));
            return ExitCodes.Ok;
        }

        Console.WriteLine($"boot task:    {(bootTask ? "registered" : "-")}");
        Console.WriteLine($"handoff task: {(handoffTask ? "registered" : "-")}");
        Console.WriteLine(hostRunning
            ? $"host running: pid {info!.Pid}, api 127.0.0.1:{info.Port}{(hostKind is null ? "" : $" ({hostKind})")}"
            : "host running: no");
        Console.WriteLine($"daemon exe:   {(File.Exists(daemonExe) ? daemonExe : "missing")}");
        Console.WriteLine($"gui exe:      {(File.Exists(guiExe) ? guiExe : "missing")}");
        return ExitCodes.Ok;
    }

    /// <summary>
    /// Handoff (闭环 2/3): stop a running daemon (daemon.stop, 15s timeout → taskkill /T /F
    /// fallback, PID-reuse guarded), wait for the discovery file to disappear, then start the
    /// GUI. All three start states (running / crashed / never started) end with the GUI
    /// launch and exit 0. The GUI exe is validated FIRST (M2): a missing GUI must never
    /// leave the machine with the daemon stopped and no host at all.
    /// </summary>
    private static async Task<int> DaemonHandoffAsync()
    {
        // M2: validate the GUI before touching the daemon — no "stopped daemon, no host" middle state.
        var cliDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var guiExe = Path.Combine(cliDir, "v2rayN.exe");
        if (!File.Exists(guiExe))
        {
            Console.Error.WriteLine("error: v2rayN.exe not found next to v2rayn-cli.exe (" + guiExe + ")");
            PrintHints(
                "the release package keeps all exes in one folder; redeploy it or copy v2rayn-cli.exe next to the host exe",
                "check exe presence with: v2rayn-cli daemon status");
            return ExitCodes.Error;
        }

        var discoveryFile = LocalApiDiscovery.FindDiscoveryFile(null);
        var info = discoveryFile is null ? null : LocalApiDiscovery.TryLoad(discoveryFile);
        // M1: a live PID only counts as the host when the process is a known v2rayN host
        // (PID reuse guard) — otherwise the snapshot is stale.
        var pidAlive = info is not null
            && LocalApiDiscovery.IsPidAlive(info.Pid)
            && DaemonProbes.IsKnownHostProcess(info.Pid);

        if (pidAlive)
        {
            Console.WriteLine($"found running host: pid {info!.Pid}, api 127.0.0.1:{info.Port}");

            // A live GUI means the handoff already happened: idempotent success.
            var pong = await TrySendAsync(info, CliCommands.Status, timeoutSeconds: 3);
            var hostKind = pong?.Data is { } d && d.TryGetProperty("host", out var h) ? h.GetString() : null;
            if (hostKind == "gui")
            {
                Console.WriteLine("host is the GUI already - nothing to hand over");
                return ExitCodes.Ok;
            }

            Console.WriteLine("sending daemon.stop …");
            var stop = await TrySendAsync(info, CliCommands.DaemonStop, timeoutSeconds: HandoffStopTimeoutSeconds);
            if (stop is { Ok: true })
            {
                Console.WriteLine("daemon accepted the stop request");
            }
            else
            {
                // M1: never kill a bare PID — the 15s window may have seen the daemon exit
                // and the PID reused by an unrelated process. Verify identity first.
                if (DaemonProbes.IsKnownHostProcess(info.Pid))
                {
                    Console.WriteLine($"daemon.stop failed ({stop?.Msg ?? "no response"}) - forcing taskkill /T /F /PID {info.Pid}");
                    RunProcess("taskkill", "/T", "/F", "/PID", info.Pid.ToString());
                }
                else
                {
                    Console.WriteLine($"daemon.stop failed ({stop?.Msg ?? "no response"}) but pid {info.Pid} is no longer a v2rayN host - skipping taskkill");
                }
            }

            // Simplified port-release wait: fixed 2s sleeps until the discovery file is gone (max 10s).
            for (var waited = 0; waited < 10; waited += 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (LocalApiDiscovery.FindDiscoveryFile(null) is null)
                {
                    break;
                }
                Console.WriteLine("  waiting for the daemon to release the discovery file …");
            }
            if (LocalApiDiscovery.FindDiscoveryFile(null) is not null)
            {
                Console.WriteLine("warning: discovery file still present; continuing anyway");
            }
        }
        else
        {
            Console.WriteLine("no running daemon found - skipping the stop step");
        }

        try
        {
            using var gui = Process.Start(new ProcessStartInfo(guiExe)
            {
                UseShellExecute = true,
                WorkingDirectory = cliDir
            });
            Console.WriteLine($"GUI launched: {guiExe}" + (gui is null ? "" : $" (pid {gui.Id})"));
            return ExitCodes.Ok;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: failed to launch the GUI: " + ex.Message);
            PrintHints(
                "check that the exe is not locked or quarantined by antivirus",
                "try starting v2rayN.exe directly (double-click)");
            return ExitCodes.Error;
        }
    }

    /// <summary>
    /// --wake / --wake-daemon: launch the matching exe next to the CLI and wait until the
    /// discovery file reappears and a TCP ping succeeds (500ms poll, deadline = timeout).
    /// Returns the live discovery info, or null on missing exe / timeout (→ exit 3).
    /// </summary>
    private static async Task<LocalApiDiscoveryInfo?> WakeHostAsync(string target, int timeoutSeconds, string? configPath)
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var exe = Path.Combine(dir, target == "daemon" ? "v2rayN.Daemon.exe" : "v2rayN.exe");
        if (!File.Exists(exe))
        {
            var flag = target == "daemon" ? "--wake-daemon" : "--wake";
            Console.Error.WriteLine($"error: cannot wake: {Path.GetFileName(exe)} not found next to v2rayn-cli.exe ({exe})");
            PrintHints(
                $"place v2rayn-cli.exe in the v2rayN install folder (same directory as {Path.GetFileName(exe)}) to enable {flag}",
                $"or start the host manually and retry without {flag}");
            return null;
        }

        Console.WriteLine($"waking {Path.GetFileName(exe)} (ready-wait limit {timeoutSeconds}s) …");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = dir
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: wake launch failed: " + ex.Message);
            return null;
        }

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            var file = LocalApiDiscovery.FindDiscoveryFile(configPath);
            var candidate = file is null ? null : LocalApiDiscovery.TryLoad(file);
            if (candidate is null
                || !LocalApiDiscovery.IsPidAlive(candidate.Pid)
                || !DaemonProbes.IsKnownHostProcess(candidate.Pid))
            {
                continue;
            }

            try
            {
                var pong = await SendRequestAsync(candidate, CliCommands.Ping, null, 2);
                if (pong is { Ok: true })
                {
                    Console.WriteLine("host is ready");
                    return candidate;
                }
            }
            catch
            {
                // Not ready yet; keep polling until the deadline.
            }
        }

        Console.Error.WriteLine($"wake timed out after {timeoutSeconds}s");
        PrintHints(
            "re-run with --wake-timeout 120 to raise the readiness limit",
            "check the GUI window and the guiLogs folder for startup errors");
        return null;
    }

    // ---- path & auto schedule (cli-fork-spec §4.5): local commands, no API round-trip ----

    private static int RunPath(List<string> tokens)
    {
        var sub = tokens.Count > 1 ? tokens[1] : null;
        // Extra positional tokens are a usage error, matching enable's --interval handling.
        var rest = tokens.Skip(2).ToList();
        switch (sub)
        {
            case "add" when rest.Count == 0:
                return PathAdd();
            case "show" when rest.Count == 0:
                return PathShow();
            default:
                if (sub is "add" or "show")
                {
                    Console.Error.WriteLine("error: unexpected token: " + rest[0]);
                }
                else
                {
                    Console.Error.WriteLine("error: path requires one of: add | show");
                }
                return ExitCodes.Usage;
        }
    }

    /// <summary>
    /// Append the CLI directory to the user PATH (HKCU\Environment\Path). Idempotent (case
    /// insensitive, trailing separators normalized). The REG_EXPAND_SZ type is kept so %VAR%
    /// segments survive — Environment.SetEnvironmentVariable(…, User) would downgrade to
    /// REG_SZ and setx truncates at 1024 chars, both are deliberately avoided (spec §4.5).
    /// </summary>
    private static int PathAdd()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("error: path add is only supported on Windows");
            return ExitCodes.Error;
        }

        var cliDir = CliDirectory();
        try
        {
            using var environment = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (environment is null)
            {
                Console.Error.WriteLine("error: cannot open HKCU\\Environment for writing");
                PrintHints(
                    "registry access was blocked (policy or security software?)",
                    "try an administrator terminal and retry");
                return ExitCodes.Error;
            }

            // Raw (unexpanded) read: %VAR% segments must survive untouched.
            var value = environment.GetValue(PathEntry.UserPathValueName, null,
                RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is not null
                && environment.GetValueKind(PathEntry.UserPathValueName)
                    is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
            {
                // A third party wrote something unexpected (REG_BINARY / REG_MULTI_SZ …):
                // refuse instead of silently replacing the whole value with the append.
                Console.Error.WriteLine($"error: user Path is {environment.GetValueKind(PathEntry.UserPathValueName)}, not a string value; refusing to modify it");
                PrintHints(
                    "this is a deliberate guard: v2rayn-cli never replaces a Path value it does not understand",
                    "fix the value manually in System Properties > Environment Variables, then run path add again");
                return ExitCodes.Error;
            }
            var raw = value as string;
            if (PathEntry.IsContained(raw, cliDir))
            {
                Console.WriteLine("path: already present");
                return ExitCodes.Ok;
            }

            var updated = PathEntry.AppendEntry(raw, cliDir);
            environment.SetValue(PathEntry.UserPathValueName, updated, RegistryValueKind.ExpandString);
            BroadcastEnvironmentChange();
            Console.WriteLine($"path: added {cliDir}");
            return ExitCodes.Ok;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: path add failed: " + ex.Message);
            return ExitCodes.Error;
        }
    }

    /// <summary>Print the current user PATH entry by entry (raw values) + CLI dir presence.</summary>
    private static int PathShow()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("error: path show is only supported on Windows");
            return ExitCodes.Error;
        }

        try
        {
            using var environment = Registry.CurrentUser.OpenSubKey("Environment");
            if (environment is null)
            {
                Console.Error.WriteLine("error: cannot open HKCU\\Environment");
                return ExitCodes.Error;
            }

            var raw = environment.GetValue(PathEntry.UserPathValueName, null,
                RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            var entries = PathEntry.Split(raw);
            var cliDir = CliDirectory();
            Console.WriteLine($"user PATH ({entries.Count} entries):");
            foreach (var entry in entries)
            {
                Console.WriteLine("  " + entry);
            }
            Console.WriteLine(PathEntry.IsContained(raw, cliDir)
                ? $"cli dir: present ({cliDir})"
                : $"cli dir: absent ({cliDir})");
            return ExitCodes.Ok;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: path show failed: " + ex.Message);
            return ExitCodes.Error;
        }
    }

    /// <summary>
    /// Tell running processes that the environment changed, so newly opened terminals pick
    /// up the updated user PATH without a logoff/logon (spec §4.5). Best effort only — the
    /// registry write has already succeeded when this runs.
    /// </summary>
    private static void BroadcastEnvironmentChange()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            const uint wmSettingChange = 0x001A;
            const uint smtoAbortIfHung = 0x0002;
            _ = SendMessageTimeout((IntPtr)0xffff /* HWND_BROADCAST */, wmSettingChange, IntPtr.Zero,
                "Environment", smtoAbortIfHung, uTimeout: 2000, out _);
        }
        catch
        {
            // Hung windows or unsupported platforms are simply ignored.
        }
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint uTimeout, out IntPtr lpdwResult);

    private static int RunAutoSchedule(List<string> tokens, bool json)
    {
        var verb = tokens.Count > 2 ? tokens[2] : null;
        // Extra positional tokens are a usage error, matching enable's --interval handling.
        switch (verb)
        {
            case "enable":
                return ScheduleEnable(tokens.Skip(3).ToList());
            case "disable" when tokens.Count == 3:
                return ScheduleDisable();
            case "status" when tokens.Count == 3:
                return ScheduleStatus(json);
            default:
                Console.Error.WriteLine(verb is "disable" or "status"
                    ? "error: unexpected token: " + tokens[3]
                    : "error: auto schedule requires one of: enable | disable | status");
                return ExitCodes.Usage;
        }
    }

    /// <summary>
    /// Register the auto-run scheduled task: `"<CLI exe>" auto run`, repeating every
    /// --interval minutes (default 30, valid 5–1440 → usage error 2 otherwise). Uses
    /// powershell Register-ScheduledTask (schtasks cannot express repetition + missed-trigger
    /// catch-up). Enable = overwrite: an existing task is deleted first, and the output says so.
    /// </summary>
    private static int ScheduleEnable(List<string> rest)
    {
        var interval = ScheduleSpec.DefaultIntervalMinutes;
        for (var i = 0; i < rest.Count; i++)
        {
            if (rest[i] == "--interval")
            {
                if (i + 1 >= rest.Count || !int.TryParse(rest[++i], out var parsed))
                {
                    Console.Error.WriteLine("error: --interval requires an integer (minutes)");
                    return ExitCodes.Usage;
                }
                interval = parsed;
            }
            else
            {
                Console.Error.WriteLine("error: unexpected token: " + rest[i]);
                return ExitCodes.Usage;
            }
        }
        if (!ScheduleSpec.IsValidIntervalMinutes(interval))
        {
            Console.Error.WriteLine($"error: --interval must be between {ScheduleSpec.MinIntervalMinutes} and {ScheduleSpec.MaxIntervalMinutes} minutes");
            return ExitCodes.Usage;
        }

        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("error: auto schedule enable is only supported on Windows");
            return ExitCodes.Error;
        }

        var cliDir = CliDirectory();
        var cliExe = Environment.ProcessPath ?? Path.Combine(cliDir, "v2rayn-cli.exe");
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";

        // Anti-injection: every variable piece goes through PsQuote (single-quote doubling);
        // the interval is a validated int; ArgumentList keeps OS-level quoting safe.
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $name = {{PsQuote(ScheduleSpec.TaskName)}}
            $existing = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
            if ($null -ne $existing) {
                Unregister-ScheduledTask -TaskName $name -Confirm:$false
                Write-Output 'SCHEDULE_REPLACED'
            }
            $action = New-ScheduledTaskAction -Execute {{PsQuote("\"" + cliExe + "\"")}} -Argument {{PsQuote(ScheduleSpec.ActionArguments)}}
            $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes {{interval}}) -RepetitionDuration ([TimeSpan]::MaxValue)
            $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 2)
            $principal = New-ScheduledTaskPrincipal -UserId {{PsQuote(user)}} -LogonType Interactive
            Register-ScheduledTask -TaskName $name -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
            Write-Output 'SCHEDULE_REGISTERED'
            """;

        var result = RunProcessCapture("powershell.exe", "-NoProfile", "-Command", script);
        if (result.ExitCode != 0 || !result.Output.Contains("SCHEDULE_REGISTERED"))
        {
            Console.Error.WriteLine("error: Register-ScheduledTask failed: " + FirstLine(result.Output));
            PrintHints(
                "retry from an administrator terminal",
                "check the task state with: v2rayn-cli auto schedule status");
            return ExitCodes.Error;
        }
        if (result.Output.Contains("SCHEDULE_REPLACED"))
        {
            Console.WriteLine($"schedule: existing task replaced (task {ScheduleSpec.TaskName})");
        }
        Console.WriteLine($"schedule: enabled, every {interval} min (task {ScheduleSpec.TaskName})");
        return ExitCodes.Ok;
    }

    /// <summary>
    /// Remove the auto-run task; a missing task is not a failure (idempotent). Existence is
    /// decided by Get-ScheduledTask's return value — never by parsing localized error text
    /// (v3 review M3 lesson).
    /// </summary>
    private static int ScheduleDisable()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("error: auto schedule disable is only supported on Windows");
            return ExitCodes.Error;
        }

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $name = {{PsQuote(ScheduleSpec.TaskName)}}
            $existing = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
            if ($null -eq $existing) {
                Write-Output 'SCHEDULE_ABSENT'
            } else {
                Unregister-ScheduledTask -TaskName $name -Confirm:$false
                Write-Output 'SCHEDULE_DELETED'
            }
            """;

        var result = RunProcessCapture("powershell.exe", "-NoProfile", "-Command", script);
        if (result.Output.Contains("SCHEDULE_ABSENT"))
        {
            Console.WriteLine($"schedule: not registered (task {ScheduleSpec.TaskName})");
            return ExitCodes.Ok;
        }
        if (result.ExitCode == 0 && result.Output.Contains("SCHEDULE_DELETED"))
        {
            Console.WriteLine($"schedule: disabled (task {ScheduleSpec.TaskName} removed)");
            return ExitCodes.Ok;
        }
        Console.Error.WriteLine("error: Unregister-ScheduledTask failed: " + FirstLine(result.Output));
        PrintHints(
            "retry from an administrator terminal",
            "check the task state with: v2rayn-cli auto schedule status");
        return ExitCodes.Error;
    }

    /// <summary>Local query: task presence + repetition interval + state. Human or --json.</summary>
    private static int ScheduleStatus(bool json)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("error: auto schedule status is only supported on Windows");
            return ExitCodes.Error;
        }

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $t = Get-ScheduledTask -TaskName {{PsQuote(ScheduleSpec.TaskName)}} -ErrorAction SilentlyContinue
            if ($null -eq $t) {
                Write-Output 'absent'
                exit 0
            }
            Write-Output 'present'
            Write-Output ('state=' + $t.State)
            $trig = @($t.Triggers)[0]
            if ($null -ne $trig) {
                Write-Output ('interval=' + $trig.Repetition.Interval)
            }
            $act = @($t.Actions)[0]
            if ($null -ne $act) {
                Write-Output ('execute=' + $act.Execute)
                Write-Output ('arguments=' + $act.Arguments)
            }
            """;

        var result = RunProcessCapture("powershell.exe", "-NoProfile", "-Command", script);
        if (result.ExitCode != 0)
        {
            Console.Error.WriteLine("error: Get-ScheduledTask failed: " + FirstLine(result.Output));
            return ExitCodes.Error;
        }

        var registered = false;
        string? state = null;
        string? intervalRaw = null;
        string? execute = null;
        string? arguments = null;
        foreach (var line in result.Output.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed == "present")
            {
                registered = true;
            }
            else if (trimmed == "absent")
            {
                registered = false;
            }
            else if (trimmed.StartsWith("state=", StringComparison.Ordinal))
            {
                state = trimmed["state=".Length..];
            }
            else if (trimmed.StartsWith("interval=", StringComparison.Ordinal))
            {
                intervalRaw = trimmed["interval=".Length..];
            }
            else if (trimmed.StartsWith("execute=", StringComparison.Ordinal))
            {
                execute = trimmed["execute=".Length..];
            }
            else if (trimmed.StartsWith("arguments=", StringComparison.Ordinal))
            {
                arguments = trimmed["arguments=".Length..];
            }
        }

        var intervalKnown = ScheduleSpec.TryParseIsoDurationMinutes(intervalRaw, out var intervalMinutes);
        if (json)
        {
            var payload = new
            {
                task = ScheduleSpec.TaskName,
                registered,
                state,
                interval_minutes = intervalKnown ? intervalMinutes : 0,
                interval_raw = intervalRaw,
                execute,
                arguments
            };
            Console.WriteLine(JsonSerializer.Serialize(payload,
                new JsonSerializerOptions(CliProtocolJson.Options) { WriteIndented = true }));
            return ExitCodes.Ok;
        }

        Console.WriteLine($"task:       {ScheduleSpec.TaskName}");
        Console.WriteLine($"registered: {(registered ? "yes" : "no")}");
        if (!registered)
        {
            return ExitCodes.Ok;
        }
        Console.WriteLine($"state:      {state ?? "-"}");
        Console.WriteLine(intervalKnown
            ? $"interval:   every {intervalMinutes} min ({intervalRaw})"
            : $"interval:   {(string.IsNullOrEmpty(intervalRaw) ? "-" : intervalRaw)}");
        Console.WriteLine($"action:     {execute ?? "-"} {arguments ?? ""}".TrimEnd());
        return ExitCodes.Ok;
    }

    /// <summary>Escape a value for embedding in a single-quoted PowerShell string literal.</summary>
    private static string PsQuote(string value)
    {
        return "'" + value.Replace("'", "''") + "'";
    }

    /// <summary>Directory holding the running CLI exe (fallback: AppContext.BaseDirectory).</summary>
    private static string CliDirectory()
    {
        return Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    }

    // ---- process helpers ----

    private static (int ExitCode, string Output) RunProcessCapture(string fileName, params string[] arguments)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output.Trim());
    }

    private static void RunProcess(string fileName, params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
            {
                psi.ArgumentList.Add(argument);
            }
            using var process = Process.Start(psi);
            process?.WaitForExit(30_000);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("  " + ex.Message);
        }
    }

    private static bool IsAdministrator()
    {
        // Windows-only API (schtasks /RUn): guard explicitly so CA1416 stays clean on the
        // platform-agnostic target; non-Windows callers are simply never administrators.
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].TrimEnd('\r');
        return line.Length == 0 ? "(no output)" : line;
    }

    private static (string Cmd, JsonElement? Params, int Timeout)? ParseCommand(List<string> tokens)
    {
        string? verb = null;
        string? noun = null;
        var rest = new List<string>();

        // sub/node/route/sysproxy take a noun; ping/status do not.
        if (tokens.Count == 0)
        {
            return null;
        }
        verb = tokens[0];
        if (verb is "sub" or "node" or "route" or "sysproxy" or "probe" or "auto")
        {
            if (tokens.Count < 2)
            {
                return null;
            }
            noun = tokens[1];
            rest = tokens.Skip(2).ToList();
        }
        else
        {
            rest = tokens.Skip(1).ToList();
        }

        switch (verb)
        {
            case "ping" when rest.Count == 0:
                return (CliCommands.Ping, null, DefaultTimeoutSeconds);
            case "status" when rest.Count == 0:
                return (CliCommands.Status, null, DefaultTimeoutSeconds);
        }

        // Per-command options.
        string? id = null;
        string? filter = null;
        string? sub = null;
        var proxy = true;
        var proxySpecified = false;
        string? target = null;
        string? proxyType = null;
        string? remarks = null;
        int? timeoutMs = null;
        var setDefault = false;
        string? url = null;
        int? top = null;
        var prefers = new List<string>();
        string? preferRemove = null;
        bool? updateSub = null;
        var dryRun = false;
        string? preferKeyword = null;

        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--id" when i + 1 < rest.Count:
                    id = rest[++i];
                    break;
                case "--proxy":
                    proxy = true;
                    proxySpecified = true;
                    break;
                case "--no-proxy":
                    proxy = false;
                    proxySpecified = true;
                    break;
                case "--sub" when i + 1 < rest.Count:
                    sub = rest[++i];
                    break;
                case "--filter" when i + 1 < rest.Count:
                    filter = rest[++i];
                    break;
                case "--remarks" when i + 1 < rest.Count:
                    remarks = rest[++i];
                    break;
                case "--timeout-ms" when i + 1 < rest.Count && int.TryParse(rest[++i], out var tms) && tms > 0:
                    timeoutMs = tms;
                    break;
                case "--set-default":
                    setDefault = true;
                    break;
                case "--target" when i + 1 < rest.Count:
                    target = rest[++i];
                    break;
                case "--url" when i + 1 < rest.Count:
                    url = rest[++i];
                    break;
                case "--top" when i + 1 < rest.Count && int.TryParse(rest[++i], out var topVal) && topVal > 0:
                    top = topVal;
                    break;
                case "--prefer" when i + 1 < rest.Count:
                    prefers.Add(rest[++i]);
                    break;
                case "--prefer-remove" when i + 1 < rest.Count:
                    preferRemove = rest[++i];
                    break;
                case "--update-sub":
                    updateSub = true;
                    break;
                case "--no-update-sub":
                    updateSub = false;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (target is null && verb is "node" or "route")
                    {
                        target = rest[i];
                    }
                    else if (target is null && verb is "probe" && noun == "remove")
                    {
                        // probe remove accepts the target positionally too.
                        target = rest[i];
                    }
                    else if (proxyType is null && verb is "sysproxy")
                    {
                        proxyType = rest[i];
                    }
                    else if (url is null && verb is "probe" && noun == "add")
                    {
                        url = rest[i];
                    }
                    else if (verb == "auto" && noun == "prefer" && target is null && rest[i] is "add" or "remove")
                    {
                        // M5: `auto prefer add|remove <keyword>` — first positional token is the direction.
                        target = rest[i];
                    }
                    else if (verb == "auto" && noun == "prefer" && target is "add" or "remove"
                             && preferKeyword is null && rest[i] is not "add" and not "remove")
                    {
                        // …the second positional token is the keyword.
                        preferKeyword = rest[i];
                    }
                    else
                    {
                        return null; // Unexpected extra token → usage error.
                    }
                    break;
            }
        }

        switch (verb, noun)
        {
            case ("probe", "list") when id is null && target is null && url is null:
                return (CliCommands.ProbeList, null, DefaultTimeoutSeconds);
            case ("probe", "add") when url is not null:
            {
                var parameters = new Dictionary<string, JsonElement>();
                parameters["url"] = JsonSerializer.SerializeToElement(url, CliProtocolJson.Options);
                if (remarks is not null)
                {
                    parameters["remarks"] = JsonSerializer.SerializeToElement(remarks, CliProtocolJson.Options);
                }
                if (timeoutMs is not null)
                {
                    parameters["timeout_ms"] = JsonSerializer.SerializeToElement(timeoutMs, CliProtocolJson.Options);
                }
                if (setDefault)
                {
                    parameters["set_default"] = JsonSerializer.SerializeToElement(true, CliProtocolJson.Options);
                }
                return (CliCommands.ProbeAdd, JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options), DefaultTimeoutSeconds);
            }
            case ("probe", "remove") when target is not null || id is not null:
                return (CliCommands.ProbeRemove, Json("target", target ?? id!), DefaultTimeoutSeconds);
            case ("probe", "test"):
            {
                var parameters = new Dictionary<string, JsonElement>();
                if (url is not null)
                {
                    parameters["url"] = JsonSerializer.SerializeToElement(url, CliProtocolJson.Options);
                }
                if (target is not null)
                {
                    parameters["target_id"] = JsonSerializer.SerializeToElement(target, CliProtocolJson.Options);
                }
                if (timeoutMs is not null)
                {
                    parameters["timeout_ms"] = JsonSerializer.SerializeToElement(timeoutMs, CliProtocolJson.Options);
                }
                var element = parameters.Count == 0
                    ? JsonSerializer.SerializeToElement(new { }, CliProtocolJson.Options)
                    : JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options);
                return (CliCommands.ProbeTest, element, ProbeTestTimeoutSeconds);
            }
            case ("auto", "show") when id is null && target is null && url is null && prefers.Count == 0 && !proxySpecified:
                return (CliCommands.AutoShow, null, DefaultTimeoutSeconds);
            case ("auto", "set"):
            {
                var parameters = new Dictionary<string, JsonElement>();
                if (target is not null)
                {
                    parameters["default_target_id"] = JsonSerializer.SerializeToElement(target, CliProtocolJson.Options);
                }
                if (top is not null)
                {
                    parameters["top_count"] = JsonSerializer.SerializeToElement(top, CliProtocolJson.Options);
                }
                if (prefers.Count > 0)
                {
                    parameters["prefer_add"] = JsonSerializer.SerializeToElement(prefers[^1], CliProtocolJson.Options);
                }
                if (preferRemove is not null)
                {
                    parameters["prefer_remove"] = JsonSerializer.SerializeToElement(preferRemove, CliProtocolJson.Options);
                }
                if (updateSub.HasValue)
                {
                    parameters["update_sub_first"] = JsonSerializer.SerializeToElement(updateSub.Value, CliProtocolJson.Options);
                }
                if (proxySpecified)
                {
                    parameters["use_proxy_for_update"] = JsonSerializer.SerializeToElement(proxy, CliProtocolJson.Options);
                }
                var element = parameters.Count == 0
                    ? JsonSerializer.SerializeToElement(new { }, CliProtocolJson.Options)
                    : JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options);
                return (CliCommands.AutoSet, element, DefaultTimeoutSeconds);
            }
            case ("auto", "run"):
            {
                var parameters = new Dictionary<string, JsonElement>();
                if (sub is not null)
                {
                    parameters["sub_id"] = JsonSerializer.SerializeToElement(sub, CliProtocolJson.Options);
                }
                if (target is not null)
                {
                    parameters["target_id"] = JsonSerializer.SerializeToElement(target, CliProtocolJson.Options);
                }
                if (url is not null)
                {
                    parameters["url"] = JsonSerializer.SerializeToElement(url, CliProtocolJson.Options);
                }
                if (top is not null)
                {
                    parameters["top"] = JsonSerializer.SerializeToElement(top, CliProtocolJson.Options);
                }
                if (prefers.Count > 0)
                {
                    parameters["prefers"] = JsonSerializer.SerializeToElement(prefers, CliProtocolJson.Options);
                }
                if (updateSub.HasValue)
                {
                    parameters["update"] = JsonSerializer.SerializeToElement(updateSub.Value, CliProtocolJson.Options);
                }
                if (proxySpecified)
                {
                    parameters["use_proxy"] = JsonSerializer.SerializeToElement(proxy, CliProtocolJson.Options);
                }
                if (dryRun)
                {
                    parameters["dry_run"] = JsonSerializer.SerializeToElement(true, CliProtocolJson.Options);
                }
                var element = parameters.Count == 0
                    ? JsonSerializer.SerializeToElement(new { }, CliProtocolJson.Options)
                    : JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options);
                return (CliCommands.AutoRun, element, AutoRunTimeoutSeconds);
            }
        }

        switch (verb, noun)
        {
            case ("sub", "list") when id is null && !proxySpecified && target is null:
                return (CliCommands.SubList, null, DefaultTimeoutSeconds);
            case ("sub", "update"):
            {
                var parameters = new Dictionary<string, JsonElement>();
                if (id is not null)
                {
                    parameters["sub_id"] = JsonSerializer.SerializeToElement(id, CliProtocolJson.Options);
                }
                if (proxySpecified && proxy)
                {
                    parameters["use_proxy"] = JsonSerializer.SerializeToElement(true, CliProtocolJson.Options);
                }
                var element = parameters.Count == 0
                    ? JsonSerializer.SerializeToElement(new { }, CliProtocolJson.Options)
                    : JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options);
                return (CliCommands.SubUpdate, element, SubUpdateTimeoutSeconds);
            }
            case ("node", "list"):
            {
                var parameters = new Dictionary<string, JsonElement>();
                if (sub is not null)
                {
                    parameters["sub_id"] = JsonSerializer.SerializeToElement(sub, CliProtocolJson.Options);
                }
                if (filter is not null)
                {
                    parameters["filter"] = JsonSerializer.SerializeToElement(filter, CliProtocolJson.Options);
                }
                var element = parameters.Count == 0
                    ? JsonSerializer.SerializeToElement(new { }, CliProtocolJson.Options)
                    : JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options);
                return (CliCommands.NodeList, element, DefaultTimeoutSeconds);
            }
            case ("node", "select") when target is not null:
                return (CliCommands.NodeSelect, Json("target", target), DefaultTimeoutSeconds);
            case ("route", "list") when rest.Count == 0:
                return (CliCommands.RouteList, null, DefaultTimeoutSeconds);
            case ("route", "set") when target is not null:
                return (CliCommands.RouteSet, Json("target", target), DefaultTimeoutSeconds);
            case ("sysproxy", "set") when SysProxyTokens.TryGetTypeValue(proxyType, out _):
                return (CliCommands.SysProxySet, Json("type", proxyType!), DefaultTimeoutSeconds);
            case ("auto", "prefer") when target is "add" or "remove":
            {
                // M5: reachable sugar for `auto prefer add|remove <keyword>` →
                // auto.set {prefer_add|prefer_remove}. The keyword is the positional token;
                // --prefer / --prefer-remove remain as fallbacks.
                var key = target == "add" ? "prefer_add" : "prefer_remove";
                var value = preferKeyword
                    ?? (target == "add"
                        ? prefers.FirstOrDefault(f => f is not "add" and not "remove")
                        : preferRemove);
                if (string.IsNullOrWhiteSpace(value))
                {
                    return null;
                }
                var parameters = new Dictionary<string, JsonElement>
                {
                    [key] = JsonSerializer.SerializeToElement(value, CliProtocolJson.Options)
                };
                return (CliCommands.AutoSet, JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options), DefaultTimeoutSeconds);
            }
            default:
                return null;
        }
    }

    private static JsonElement Json(string key, string value)
    {
        var dictionary = new Dictionary<string, JsonElement>
        {
            [key] = JsonSerializer.SerializeToElement(value, CliProtocolJson.Options)
        };
        return JsonSerializer.SerializeToElement(dictionary, CliProtocolJson.Options);
    }

    private static int MapExitCode(int code)
    {
        return code switch
        {
            CliErrors.Ok => ExitCodes.Ok,
            CliErrors.Busy or CliErrors.AutoRunInProgress => ExitCodes.Timeout,
            CliErrors.TargetNotFound or CliErrors.TargetAmbiguous => ExitCodes.TargetProblem,
            CliErrors.MalformedRequest or CliErrors.UnknownCommand => ExitCodes.Usage,
            _ => ExitCodes.Error
        };
    }

    /// <summary>
    /// Append an actionable `  hints:` block on stderr: English, lowercase imperative,
    /// one line per hint — mirrors the existing `hint: ...` style without touching stdout.
    /// </summary>
    private static void PrintHints(params string[] hints)
    {
        Console.Error.WriteLine("  hints:");
        foreach (var hint in hints)
        {
            Console.Error.WriteLine("    " + hint);
        }
    }

    /// <summary>
    /// Hints for "discovery file not found" (host not running, no --wake flag given).
    /// With an explicit --config only two checks are offered; otherwise every searched
    /// candidate path (LocalApiDiscovery.GetCandidatePaths()) is listed with its wake /
    /// --config next steps.
    /// </summary>
    private static void PrintNotFoundHints(bool explicitConfig)
    {
        if (explicitConfig)
        {
            PrintHints(
                "confirm the path points to the running host's guiConfigs\\localapi.json",
                "start v2rayN first, then retry");
            return;
        }

        Console.Error.WriteLine("  searched:");
        foreach (var candidate in LocalApiDiscovery.GetCandidatePaths())
        {
            Console.Error.WriteLine("    " + candidate + (File.Exists(candidate) ? "" : " (missing)"));
        }
        var dir = CliDirectory();
        var guiExePresent = File.Exists(Path.Combine(dir, "v2rayN.exe"));
        var daemonExePresent = File.Exists(Path.Combine(dir, "v2rayN.Daemon.exe"));
        var hints = new List<string> { "start v2rayN, then retry" };
        if (guiExePresent || daemonExePresent)
        {
            hints.Add("or re-run with --wake (or --wake-daemon for the background daemon) to launch a host and wait");
        }
        else
        {
            hints.Add("to enable --wake, place v2rayn-cli.exe next to v2rayN.exe (same install folder)");
        }
        hints.Add("if the host lives elsewhere: --config <path to its guiConfigs\\localapi.json>");
        hints.Add("inspect host state with: v2rayn-cli daemon status");
        PrintHints(hints.ToArray());
    }

    /// <summary>
    /// Hints for known business error codes, printed after the plain error line (and after
    /// per-item results, so "results above" wording stays true). No match → no output.
    /// Exit codes are unaffected.
    /// </summary>
    private static void PrintResponseHints(int code, string cmd)
    {
        switch (code)
        {
            case CliErrors.Unauthorized:
                PrintHints(
                    "the host restarted and its token changed; retry once",
                    "if it keeps failing, delete guiConfigs\\localapi.json and restart the host");
                break;
            case CliErrors.VersionUnsupported:
                PrintHints(
                    "the CLI and the host come from different release packages; update both from the same package");
                break;
            case CliErrors.Busy:
                PrintHints(
                    "another switch is in progress (often a scheduled auto.run); retry later",
                    "check with: v2rayn-cli auto schedule status");
                break;
            case CliErrors.AutoRunInProgress:
                PrintHints(
                    "an auto.run is already in progress (maybe triggered by the scheduled task); retry later",
                    "check the schedule with: v2rayn-cli auto schedule status");
                break;
            case CliErrors.GuiNotReady:
                PrintHints(
                    "the GUI is still starting up; wait a few seconds and retry");
                break;
            case CliErrors.UpdateInProgress:
                PrintHints(
                    "a subscription update is running; wait for it to finish",
                    "inspect subscriptions with: v2rayn-cli sub list");
                break;
            case CliErrors.TargetNotFound:
                PrintHints(
                    "list targets first: node list / route list / probe list",
                    "remarks matching is case-sensitive");
                break;
            case CliErrors.TargetAmbiguous:
                PrintHints(
                    "use the indexId shown by node list, or a longer unique substring");
                break;
            case CliErrors.SubUpdateFailed when cmd is CliCommands.SubUpdate or CliCommands.AutoRun:
                PrintHints(
                    "check the subscription URLs and basic connectivity",
                    "retry with --proxy / --no-proxy to switch the update path");
                break;
            case CliErrors.SysProxyApplyTimeout:
                PrintHints(
                    "verify the system proxy state manually; retry if it did not apply");
                break;
            case CliErrors.InternalError:
                PrintHints(
                    "check the host logs (guiLogs folder), then retry");
                break;
        }
    }

    /// <summary>One examples line for the failed command's first word; otherwise point at --help.</summary>
    private static void PrintUsageExamples(string verb)
    {
        var examples = verb switch
        {
            "sub" => "sub list | sub update [--id <subId>]",
            "node" => "node list | node select <target>",
            "route" => "route list | route set <target>",
            "sysproxy" => "sysproxy set clear|auto|unchanged|pac",
            "probe" => "probe list | probe test | probe add <url>",
            "auto" => "auto run | auto show | auto schedule status",
            "daemon" => "daemon status | daemon handoff",
            _ => null
        };
        Console.Error.WriteLine(examples is null ? "see: v2rayn-cli --help" : "examples: " + examples);
    }

    private static void PrintJson(CliResponse response)
    {
        var payload = new
        {
            ok = response.Ok,
            code = response.Code,
            msg = response.Msg,
            data = response.Data
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions(CliProtocolJson.Options)
        {
            WriteIndented = true
        }));
    }

    private static void PrintHuman(string cmd, CliResponse response)
    {
        if (!response.Ok)
        {
            Console.Error.WriteLine($"error: {response.Msg} (code {response.Code})");
            if (response.Data is { } data && cmd == CliCommands.SubUpdate)
            {
                PrintSubUpdateResults(data);
            }
            PrintResponseHints(response.Code, cmd);
            return;
        }

        switch (cmd)
        {
            case CliCommands.Ping:
            {
                var apiV = response.Data?.TryGetProperty("api_v", out var av) == true ? av.GetInt32() : 0;
                var appVersion = response.Data?.TryGetProperty("app_version", out var version) == true ? version.GetString() : "?";
                var uptimeSec = response.Data?.TryGetProperty("uptime_sec", out var up) == true ? up.GetInt64() : 0;
                Console.WriteLine($"api v{apiV} | app {appVersion} | uptime {FormatDuration(uptimeSec)}");
                break;
            }
            case CliCommands.Status:
                PrintStatus(response.Data);
                break;
            case CliCommands.SubList:
                PrintTable(response.Data, "id", "remarks", "enabled", "update_time", "subscriptions");
                break;
            case CliCommands.NodeList:
                PrintNodeList(response.Data);
                break;
            case CliCommands.RouteList:
                PrintRouteList(response.Data);
                break;
            case CliCommands.SubUpdate:
                Console.WriteLine("subscription update finished:");
                if (response.Data is { } d)
                {
                    PrintSubUpdateResults(d);
                }
                break;
            case CliCommands.NodeSelect:
            {
                var remarks = response.Data?.TryGetProperty("remarks", out var r) == true ? r.GetString() : "?";
                var changed = response.Data?.TryGetProperty("changed", out var c) == true && c.GetBoolean();
                Console.WriteLine($"node: {remarks} ({(changed ? "changed" : "already active")})");
                break;
            }
            case CliCommands.RouteSet:
            {
                var remarks = response.Data?.TryGetProperty("remarks", out var r) == true ? r.GetString() : "?";
                var changed = response.Data?.TryGetProperty("changed", out var c) == true && c.GetBoolean();
                Console.WriteLine($"route: {remarks} ({(changed ? "changed" : "already active")})");
                break;
            }
            case CliCommands.SysProxySet:
            {
                var type = response.Data?.TryGetProperty("type", out var t) == true ? t.GetString() : "?";
                var changed = response.Data?.TryGetProperty("changed", out var c) == true && c.GetBoolean();
                Console.WriteLine($"sysproxy: {type} ({(changed ? "changed" : "unchanged")})");
                break;
            }
            case CliCommands.ProbeList:
                PrintProbeList(response.Data);
                break;
            case CliCommands.ProbeAdd:
            {
                var remarks = response.Data?.TryGetProperty("remarks", out var r) == true ? r.GetString() : "?";
                var id = response.Data?.TryGetProperty("id", out var i) == true ? i.GetString() : "?";
                var isDefault = response.Data?.TryGetProperty("is_default", out var defFlag) == true && defFlag.GetBoolean();
                Console.WriteLine($"probe target: {remarks} ({id}){(isDefault ? " [default]" : "")}");
                break;
            }
            case CliCommands.ProbeRemove:
            {
                var remarks = response.Data?.TryGetProperty("remarks", out var r) == true ? r.GetString() : "?";
                Console.WriteLine($"probe target removed: {remarks}");
                break;
            }
            case CliCommands.ProbeTest:
                PrintProbeTest(response.Data);
                break;
            case CliCommands.AutoShow or CliCommands.AutoSet:
                PrintAutoConfig(response.Data);
                break;
            case CliCommands.AutoRun:
                PrintAutoRun(response.Data);
                break;
            default:
                PrintJson(response);
                break;
        }
    }

    private static void PrintProbeList(JsonElement? data)
    {
        if (data is not { } d || !d.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        var rows = new List<(string Default, string Remarks, string Id, string Url, int TimeoutMs)>();
        foreach (var item in targets.EnumerateArray())
        {
            var isDefault = item.TryGetProperty("is_default", out var def) && def.GetBoolean() ? "*" : "";
            var remarks = item.TryGetProperty("remarks", out var r) ? r.GetString() : "";
            var id = item.TryGetProperty("id", out var i) ? i.GetString() : "";
            var url = item.TryGetProperty("url", out var u) ? u.GetString() : "";
            var timeoutMs = item.TryGetProperty("timeout_ms", out var t) && t.TryGetInt32(out var tv) ? tv : 0;
            rows.Add((isDefault, remarks ?? "", id ?? "", url ?? "", timeoutMs));
        }

        var w1 = Math.Max("".Length, rows.Max(r => r.Default.Length));
        var w2 = Math.Max("remarks".Length, rows.Max(r => r.Remarks.Length));
        var w3 = Math.Max("id".Length, rows.Max(r => r.Id.Length));
        Console.WriteLine($"{" ".PadRight(w1)} {("remarks").PadRight(w2)}  {("id").PadRight(w3)}  timeout_ms  url");
        foreach (var row in rows)
        {
            Console.WriteLine($"{row.Default.PadRight(w1)} {row.Remarks.PadRight(w2)}  {row.Id.PadRight(w3)}  {row.TimeoutMs,10}  {row.Url}");
        }
        Console.WriteLine($"total: {rows.Count}");
    }

    private static void PrintProbeTest(JsonElement? data)
    {
        if (data is not { } d)
        {
            return;
        }
        var ok = d.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
        var url = d.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : "?";
        var delay = d.TryGetProperty("delay_ms", out var delayEl) && delayEl.TryGetInt32(out var dv) ? dv : -1;
        var status = d.TryGetProperty("http_status", out var statusEl) && statusEl.ValueKind == JsonValueKind.Number
            ? statusEl.GetInt32().ToString()
            : "-";
        var error = d.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String ? errEl.GetString() : null;

        Console.WriteLine(ok
            ? $"probe ok: {url}  {delay}ms  http {status}"
            : $"probe FAILED: {url}  {error ?? "unreachable"}");
    }

    private static void PrintAutoConfig(JsonElement? data)
    {
        if (data is not { } d)
        {
            return;
        }
        var defaultTarget = d.TryGetProperty("default_target_id", out var dt) ? dt.GetString() : null;
        var topCount = d.TryGetProperty("top_count", out var tc) && tc.TryGetInt32(out var tcv) ? tcv : 0;
        var updateFirst = d.TryGetProperty("update_sub_first", out var us) && us.GetBoolean();
        var useProxy = d.TryGetProperty("use_proxy_for_update", out var up) && up.GetBoolean();

        var prefers = "-";
        if (d.TryGetProperty("prefer_filters", out var pf) && pf.ValueKind == JsonValueKind.Array)
        {
            var items = pf.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
            prefers = items.Count > 0 ? string.Join(", ", items) : "-";
        }

        Console.WriteLine($"default target: {defaultTarget ?? "-"}");
        Console.WriteLine($"top count:      {topCount}");
        Console.WriteLine($"prefer:         {prefers}");
        Console.WriteLine($"update first:   {(updateFirst ? "yes" : "no")}");
        Console.WriteLine($"update proxy:   {(useProxy ? "yes" : "no")}");
    }

    private static void PrintAutoRun(JsonElement? data)
    {
        if (data is not { } d)
        {
            return;
        }

        var switched = d.TryGetProperty("switched", out var sw) && sw.GetBoolean();
        var from = "-";
        if (d.TryGetProperty("from_node", out var fn) && fn.ValueKind == JsonValueKind.Object)
        {
            from = fn.TryGetProperty("remarks", out var fr) && fr.GetString() is { Length: > 0 } s ? s : from;
        }

        if (d.TryGetProperty("sub_update", out var su) && su.ValueKind == JsonValueKind.Object
            && su.TryGetProperty("results", out var sur) && sur.ValueKind == JsonValueKind.Array)
        {
            Console.WriteLine("subscription update:");
            foreach (var item in sur.EnumerateArray())
            {
                var ok = item.TryGetProperty("ok", out var o) && o.GetBoolean();
                var remarks = item.TryGetProperty("remarks", out var r) ? r.GetString() : "";
                var nodeCount = item.TryGetProperty("node_count", out var n) && n.TryGetInt32(out var nv) ? nv : 0;
                Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {remarks} nodes {nodeCount}");
            }
        }

        if (d.TryGetProperty("current_probe", out var cp) && cp.ValueKind == JsonValueKind.Object)
        {
            var cpOk = cp.TryGetProperty("ok", out var co) && co.GetBoolean();
            var cpUrl = cp.TryGetProperty("url", out var cu) ? cu.GetString() : "?";
            var cpDelay = cp.TryGetProperty("delay_ms", out var cd) && cd.TryGetInt32(out var cdv) ? cdv : -1;
            Console.WriteLine($"current node: {(cpOk ? $"reachable ({cpDelay}ms)" : "unreachable")}");
            Console.WriteLine($"probe target: {cpUrl}");
        }

        if (d.TryGetProperty("realping", out var rp) && rp.ValueKind == JsonValueKind.Object)
        {
            var tested = rp.TryGetProperty("tested", out var te) && te.TryGetInt32(out var tev) ? tev : 0;
            var reachable = rp.TryGetProperty("reachable", out var re) && re.TryGetInt32(out var rev) ? rev : 0;
            Console.WriteLine($"realping:     {reachable}/{tested} reachable");
        }

        if (d.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array && cands.GetArrayLength() > 0)
        {
            Console.WriteLine("candidates:");
            foreach (var item in cands.EnumerateArray())
            {
                var prefer = item.TryGetProperty("prefer", out var p) && p.GetBoolean() ? "*" : "";
                var remarks = item.TryGetProperty("remarks", out var r) ? r.GetString() : "";
                var delay = item.TryGetProperty("delay_ms", out var dl) && dl.TryGetInt32(out var dv) ? dv : -1;
                Console.WriteLine($"  {prefer} {remarks}  {delay}ms");
            }
        }

        string? verifiedRemarks = null;
        if (d.TryGetProperty("verified", out var vf) && vf.ValueKind == JsonValueKind.Object
            && vf.TryGetProperty("remarks", out var vr))
        {
            verifiedRemarks = vr.GetString();
            if (verifiedRemarks is { Length: > 0 })
            {
                Console.WriteLine($"verified:     {verifiedRemarks}");
            }
        }

        if (d.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
        {
            Console.WriteLine($"error:        {err.GetString()}");
        }

        Console.WriteLine(switched
            ? $"switched:     {verifiedRemarks ?? "?"} (from {from})"
            : $"switched:     no (still on {from})");
    }

    private static void PrintStatus(JsonElement? data)
    {
        if (data is not { } d)
        {
            return;
        }
        var sysProxy = d.TryGetProperty("sys_proxy", out var sp) ? sp.GetString() : "?";
        var coreType = d.TryGetProperty("core", out var core) && core.TryGetProperty("type", out var ct) ? ct.GetString() : "?";
        var coreRunning = d.TryGetProperty("core", out var core2) && core2.TryGetProperty("running", out var cr) && cr.GetBoolean();
        var socks = d.TryGetProperty("ports", out var ports) && ports.TryGetProperty("socks", out var sk) ? sk.GetInt32() : 0;

        var activeNode = "-";
        if (d.TryGetProperty("active_node", out var node) && node.ValueKind == JsonValueKind.Object)
        {
            var remarks = node.TryGetProperty("remarks", out var nr) ? nr.GetString() : null;
            activeNode = string.IsNullOrEmpty(remarks) ? "-" : remarks;
        }
        var activeRoute = "-";
        if (d.TryGetProperty("active_routing", out var routing) && routing.ValueKind == JsonValueKind.Object)
        {
            var remarks = routing.TryGetProperty("remarks", out var rr) ? rr.GetString() : null;
            activeRoute = string.IsNullOrEmpty(remarks) ? "-" : remarks;
        }

        Console.WriteLine($"sysproxy: {sysProxy}");
        Console.WriteLine($"node:     {activeNode}");
        Console.WriteLine($"route:    {activeRoute}");
        Console.WriteLine($"core:     {coreType} ({(coreRunning ? "running" : "stopped")})");
        Console.WriteLine($"socks:    127.0.0.1:{socks}");
    }

    private static void PrintNodeList(JsonElement? data)
    {
        if (data is not { } d || d.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        var rows = new List<(string Current, string Remarks, string Type, string Address, string Sub)>();
        foreach (var item in d.EnumerateArray())
        {
            var current = item.TryGetProperty("current", out var c) && c.GetBoolean() ? "*" : "";
            var remarks = item.TryGetProperty("remarks", out var r) ? r.GetString() : "";
            var type = item.TryGetProperty("config_type", out var t) ? t.GetString() : "";
            var address = item.TryGetProperty("address", out var a) ? a.GetString() : "";
            var port = item.TryGetProperty("port", out var p) && p.TryGetInt32(out var portNum) ? portNum : 0;
            var sub = item.TryGetProperty("sub_remarks", out var s) ? s.GetString() : "";
            rows.Add((current, remarks ?? "", type ?? "", $"{address}:{port}", sub ?? ""));
        }

        var w1 = Math.Max("".Length, rows.Max(r => r.Current.Length));
        var w2 = Math.Max("remarks".Length, rows.Max(r => r.Remarks.Length));
        var w3 = Math.Max("type".Length, rows.Max(r => r.Type.Length));
        var w4 = Math.Max("address".Length, rows.Max(r => r.Address.Length));
        var w5 = Math.Max("sub".Length, rows.Max(r => r.Sub.Length));
        Console.WriteLine($"{" ".PadRight(w1)} {("remarks").PadRight(w2)}  {("type").PadRight(w3)}  {("address").PadRight(w4)}  {("sub").PadRight(w5)}");
        foreach (var row in rows)
        {
            Console.WriteLine($"{row.Current.PadRight(w1)} {row.Remarks.PadRight(w2)}  {row.Type.PadRight(w3)}  {row.Address.PadRight(w4)}  {row.Sub.PadRight(w5)}");
        }
        Console.WriteLine($"total: {rows.Count}");
    }

    private static void PrintRouteList(JsonElement? data)
    {
        if (data is not { } d || d.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        var rows = new List<(string Active, string Remarks, int Rules, bool Enabled)>();
        foreach (var item in d.EnumerateArray())
        {
            var active = item.TryGetProperty("is_active", out var a) && a.GetBoolean() ? "*" : "";
            var remarks = item.TryGetProperty("remarks", out var r) ? r.GetString() : "";
            var rules = item.TryGetProperty("rule_num", out var n) && n.TryGetInt32(out var n2) ? n2 : 0;
            var enabled = item.TryGetProperty("enabled", out var e) && e.GetBoolean();
            rows.Add((active, remarks ?? "", rules, enabled));
        }

        var w1 = Math.Max("".Length, rows.Max(r => r.Active.Length));
        var w2 = Math.Max("remarks".Length, rows.Max(r => r.Remarks.Length));
        Console.WriteLine($"{" ".PadRight(w1)} {("remarks").PadRight(w2)}  rules  enabled");
        foreach (var row in rows)
        {
            Console.WriteLine($"{row.Active.PadRight(w1)} {row.Remarks.PadRight(w2)}  {row.Rules,5}  {row.Enabled}");
        }
        Console.WriteLine($"total: {rows.Count}");
    }

    private static void PrintTable(JsonElement? data, params string[] columns)
    {
        if (data is not { } d || d.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var item in d.EnumerateArray())
        {
            var values = columns.Select(col =>
                item.TryGetProperty(col, out var v) ? v.ToString() ?? "" : "");
            Console.WriteLine(string.Join("  ", values));
        }
        var count = d.GetArrayLength();
        Console.WriteLine($"total: {count}");
    }

    private static void PrintSubUpdateResults(JsonElement data)
    {
        if (!data.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var item in results.EnumerateArray())
        {
            var subId = item.TryGetProperty("sub_id", out var id) ? id.GetString() : "";
            var remarks = item.TryGetProperty("remarks", out var r) ? r.GetString() : "";
            var ok = item.TryGetProperty("ok", out var o) && o.GetBoolean();
            var nodeCount = item.TryGetProperty("node_count", out var n) && n.TryGetInt32(out var n2) ? n2 : 0;
            var beforeCount = item.TryGetProperty("before_count", out var b) && b.TryGetInt32(out var b2) ? b2 : 0;
            var msg = item.TryGetProperty("msg", out var m) ? m.GetString() : "";
            Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {remarks} ({subId}) nodes {beforeCount} -> {nodeCount}  {msg}");
        }
    }

    private static string FormatDuration(long totalSeconds)
    {
        if (totalSeconds < 60)
        {
            return $"{totalSeconds}s";
        }
        if (totalSeconds < 3600)
        {
            return $"{totalSeconds / 60}m{totalSeconds % 60:D2}s";
        }
        return $"{totalSeconds / 3600}h{(totalSeconds % 3600) / 60:D2}m";
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
        v2rayn-cli - control the v2rayN desktop app through its embedded Local API

        usage:
          v2rayn-cli ping
          v2rayn-cli status
          v2rayn-cli sub list
          v2rayn-cli sub update [--id <subId>] [--proxy]
          v2rayn-cli node list [--sub <subId>] [--filter <keyword>]
          v2rayn-cli node select <indexId|remarks>
          v2rayn-cli route list
          v2rayn-cli route set <id|remarks>
          v2rayn-cli sysproxy set clear|auto|unchanged|pac
          v2rayn-cli probe list
          v2rayn-cli probe add <url> [--remarks <name>] [--timeout-ms <ms>] [--set-default]
          v2rayn-cli probe remove <id|remarks>
          v2rayn-cli probe test [--target <id|remarks>] [--url <url>] [--timeout-ms <ms>]
          v2rayn-cli auto show
          v2rayn-cli auto set [--target <id|remarks>] [--top <n>] [--prefer <keyword>]
                              [--prefer-remove <keyword>] [--update-sub|--no-update-sub]
                              [--proxy|--no-proxy]
          v2rayn-cli auto run [--sub <subId>] [--target <id|remarks>] [--url <url>]
                              [--top <n>] [--prefer <keyword>] [--update-sub|--no-update-sub]
                              [--proxy|--no-proxy] [--dry-run]
          v2rayn-cli auto prefer add|remove <keyword>
          v2rayn-cli path add           add the CLI directory to the user PATH (idempotent)
          v2rayn-cli path show          print user PATH entries + CLI directory presence
          v2rayn-cli auto schedule enable [--interval <minutes>]
                                        register the periodic auto-run task (default 30,
                                        valid 5-1440; enable overwrites an existing task)
          v2rayn-cli auto schedule disable
                                        remove the auto-run task (idempotent)
          v2rayn-cli auto schedule status
                                        auto-run task presence, interval, state (--json)
          v2rayn-cli daemon enable      register boot + handoff scheduled tasks (admin)
          v2rayn-cli daemon disable     remove the scheduled tasks (idempotent)
          v2rayn-cli daemon status      scheduled tasks, running host, exe presence
          v2rayn-cli daemon handoff     stop the daemon, start the GUI (idempotent)

        path add/show and auto schedule enable/disable/status are local commands: they
        work without the GUI or daemon running and never touch the Local API.

        options:
          --json            print the raw response JSON (indented)
          --config <path>   path to guiConfigs/localapi.json
          --timeout <sec>   response timeout (default 20, sub.update 150, auto.run 330)
          --wake            no live host? start v2rayN.exe next to the CLI and wait for it
          --wake-daemon     same, but start v2rayN.Daemon.exe
          --wake-timeout <sec>  wake readiness limit (default 60)
          --help            show this help

        exit codes:
          0 success
          1 error (auth, version, sub update, sysproxy timeout, internal,
                   probe.test unreachable, auto.run no working node found,
                   daemon.stop against a GUI host, daemon enable without admin,
                   GUI exe missing during handoff)
          2 usage error / unknown command / malformed request
          3 v2rayN GUI is not running (or wake failed / no matching exe)
          4 busy / timeout
          5 target not found or ambiguous
        """);
    }
}
