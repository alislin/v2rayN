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
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count == 0)
        {
            PrintHelp();
            return ExitCodes.Usage;
        }

        // Parse command → (cmd, params, timeoutSeconds default).
        var parsed = ParseCommand(positional);
        if (parsed is null)
        {
            Console.Error.WriteLine("error: unknown or incomplete command: " + string.Join(' ', positional));
            Console.Error.WriteLine("see: v2rayn-cli --help");
            return ExitCodes.Usage;
        }
        var (cmd, parameters, defaultTimeout) = parsed.Value;
        var effectiveTimeout = timeoutSeconds ?? defaultTimeout;

        // Discovery (spec §2): explicit → exe dir → cwd → %LOCALAPPDATA%; dead pid counts as not running.
        var discoveryFile = LocalApiDiscovery.FindDiscoveryFile(configPath);
        if (discoveryFile is null)
        {
            Console.Error.WriteLine("v2rayN GUI is not running (discovery file not found)");
            return ExitCodes.GuiNotRunning;
        }
        var info = LocalApiDiscovery.TryLoad(discoveryFile);
        if (info is null)
        {
            Console.Error.WriteLine("v2rayN GUI is not running (discovery file unreadable: " + discoveryFile + ")");
            return ExitCodes.GuiNotRunning;
        }
        if (!LocalApiDiscovery.IsPidAlive(info.Pid))
        {
            Console.Error.WriteLine("v2rayN GUI is not running (pid " + info.Pid + " is dead)");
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
            return ExitCodes.Timeout;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            Console.Error.WriteLine("v2rayN GUI is not running (connection failed: " + ex.Message + ")");
            return ExitCodes.GuiNotRunning;
        }

        if (response is null)
        {
            Console.Error.WriteLine("v2rayN GUI is not running (connection closed without response)");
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
        return MapExitCode(response.Code);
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
        if (verb is "sub" or "node" or "route" or "sysproxy")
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
        var proxy = false;
        string? target = null;
        string? proxyType = null;

        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--id" when i + 1 < rest.Count:
                    id = rest[++i];
                    break;
                case "--proxy":
                    proxy = true;
                    break;
                case "--sub" when i + 1 < rest.Count:
                    sub = rest[++i];
                    break;
                case "--filter" when i + 1 < rest.Count:
                    filter = rest[++i];
                    break;
                default:
                    if (target is null && verb is "node" or "route")
                    {
                        target = rest[i];
                    }
                    else if (proxyType is null && verb is "sysproxy")
                    {
                        proxyType = rest[i];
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
            case ("sub", "list") when id is null && !proxy:
                return (CliCommands.SubList, null, DefaultTimeoutSeconds);
            case ("sub", "update"):
            {
                var parameters = new Dictionary<string, JsonElement>();
                if (id is not null)
                {
                    parameters["sub_id"] = JsonSerializer.SerializeToElement(id, CliProtocolJson.Options);
                }
                if (proxy)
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
            CliErrors.Busy => ExitCodes.Timeout,
            CliErrors.TargetNotFound or CliErrors.TargetAmbiguous => ExitCodes.TargetProblem,
            CliErrors.MalformedRequest or CliErrors.UnknownCommand => ExitCodes.Usage,
            _ => ExitCodes.Error
        };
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
            default:
                PrintJson(response);
                break;
        }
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

        options:
          --json            print the raw response JSON (indented)
          --config <path>   path to guiConfigs/localapi.json
          --timeout <sec>   response timeout (default 20, sub.update 150)
          --help            show this help

        exit codes:
          0 success
          1 error (auth, version, sub update, sysproxy timeout, internal)
          2 usage error / unknown command / malformed request
          3 v2rayN GUI is not running
          4 busy / timeout
          5 target not found or ambiguous
        """);
    }
}
