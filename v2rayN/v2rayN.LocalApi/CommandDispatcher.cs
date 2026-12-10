namespace v2rayN.LocalApi;

/// <summary>
/// Table-driven cmd → handler dispatch (spec §3, §5): read commands on the thread pool,
/// write commands through WriteHandlers (gates + UI-thread refresh fan-out).
/// </summary>
public sealed class CommandDispatcher
{
    private readonly LocalApiOptions _options;
    private readonly WriteHandlers _write;
    private readonly AutoSwitchHandlers _auto;

    public CommandDispatcher(LocalApiOptions options, LocalMutationGate gate)
    {
        _options = options;
        _write = new WriteHandlers(options, gate);
        _auto = new AutoSwitchHandlers(options, gate, _write);
    }

    public async Task<CliResponse> DispatchAsync(CliRequest request)
    {
        return request.Cmd switch
        {
            CliCommands.Ping => await Task.Run(Ping),
            CliCommands.Status => await ExecuteAsync(() => StatusAsync(_options.HostKind)),
            CliCommands.SubList => await ExecuteAsync(SubListAsync),
            CliCommands.NodeList => await ExecuteAsync(() => NodeListAsync(request.Params)),
            CliCommands.RouteList => await ExecuteAsync(RouteListAsync),
            CliCommands.SubUpdate => await ExecuteAsync(() => _write.SubUpdateAsync(request.Params)),
            CliCommands.NodeSelect => await ExecuteAsync(() => _write.NodeSelectAsync(request.Params)),
            CliCommands.RouteSet => await ExecuteAsync(() => _write.RouteSetAsync(request.Params)),
            CliCommands.SysProxySet => await ExecuteAsync(() => _write.SysProxySetAsync(request.Params)),

            // R5 probe (cli-fork-spec §4): fork-config reads/writes plus proxy URL probe.
            CliCommands.ProbeList => await ExecuteAsync(ProbeHandlers.ProbeListAsync),
            CliCommands.ProbeAdd => await ExecuteAsync(() => ProbeHandlers.ProbeAddAsync(request.Params)),
            CliCommands.ProbeRemove => await ExecuteAsync(() => ProbeHandlers.ProbeRemoveAsync(request.Params)),
            CliCommands.ProbeTest => await ExecuteAsync(() => ProbeHandlers.ProbeTestAsync(request.Params)),

            // R6 auto switch: policy show/set + single-slot orchestrated run (2003 when busy).
            CliCommands.AutoShow => await ExecuteAsync(AutoSwitchHandlers.AutoShowAsync),
            CliCommands.AutoSet => await ExecuteAsync(() => AutoSwitchHandlers.AutoSetAsync(request.Params)),
            CliCommands.AutoRun => await ExecuteAsync(() => _auto.AutoRunAsync(request.Params)),

            // R7 daemon (cli-fork-spec §11): graceful daemon shutdown; GUI hosts → 5000/not_supported.
            CliCommands.DaemonStop => await ExecuteAsync(() => DaemonHandlers.DaemonStopAsync(_options)),

            _ => CliResponse.Fail(CliErrors.UnknownCommand, CliMsgs.UnknownCommand)
        };
    }

    /// <summary>Commands that need the in-process config; not initialized / exiting → 2001 (spec §4).</summary>
    private static async Task<CliResponse> ExecuteAsync(Func<Task<CliResponse>> handler)
    {
        if (!ConfigState.Instance.IsInitialized)
        {
            return CliResponse.Fail(CliErrors.GuiNotReady, CliMsgs.GuiNotReady);
        }

        return await handler();
    }

    private static CliResponse Ping()
    {
        var appVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";
        long uptimeSec;
        try
        {
            uptimeSec = (long)(DateTimeOffset.UtcNow - Process.GetCurrentProcess().StartTime).TotalSeconds;
        }
        catch
        {
            uptimeSec = 0;
        }

        var data = CliProtocolJson.SerializeToElement(new
        {
            api_v = CliCommands.Version,
            app_version = appVersion,
            uptime_sec = uptimeSec
        });
        return CliResponse.Success(data);
    }

    private static async Task<CliResponse> StatusAsync(string host)
    {
        var config = ConfigState.Instance.Current;

        ProfileItem? node = null;
        RoutingItem? routing = null;
        try
        {
            node = await ConfigTextHandler.GetDefaultServer();
            routing = (await ConfigDbQuery.RoutingItems())?.FirstOrDefault(t => t.IsActive);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("LocalApi.StatusAsync", ex);
        }

        // Type-level "a proxy core was loaded" signal. CoreManager keeps its ProcessService
        // private, so there is no public process-liveness accessor (v2rayN.WebAPI snapshots
        // PIDs itself for the same reason). Documented limitation, see spec §3.
        var coreType = AppManager.Instance.RunningCoreType;
        var coreRunning = AppManager.Instance.IsRunningCore(coreType);

        var data = CliProtocolJson.SerializeToElement(new
        {
            host,
            sys_proxy = SysProxyTokens.TokenForTypeValue((int)config.SystemProxyItem.SysProxyType),
            active_node = node is null
                ? null
                : new { index_id = node.IndexId, remarks = node.Remarks, subid = node.Subid },
            active_routing = routing is null
                ? null
                : new { id = routing.Id, remarks = routing.Remarks },
            ports = new { socks = AppManager.Instance.GetLocalPort(EInboundProtocol.socks) },
            core = new { type = coreType.ToString(), running = coreRunning }
        });
        return CliResponse.Success(data);
    }

    private static async Task<CliResponse> SubListAsync()
    {
        var subs = await ConfigDbQuery.SubItems();
        var data = CliProtocolJson.SerializeToElement((subs ?? []).Select(t => new
        {
            id = t.Id,
            remarks = t.Remarks,
            enabled = t.Enabled,
            update_time = t.UpdateTime
        }).ToList());
        return CliResponse.Success(data);
    }

    private static async Task<CliResponse> NodeListAsync(JsonElement? parameters)
    {
        NodeListParams param;
        try
        {
            param = parameters is null
                ? new NodeListParams()
                : (parameters.Value.Deserialize<NodeListParams>(CliProtocolJson.Options) ?? new NodeListParams());
        }
        catch (JsonException)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        var models = await ConfigDbQuery.ProfileModels(param.SubId, param.Filter) ?? [];
        var current = ConfigState.Instance.Current.IndexId;
        var data = CliProtocolJson.SerializeToElement(models.Select(t => new
        {
            index_id = t.IndexId,
            remarks = t.Remarks,
            config_type = t.ConfigType,
            address = t.Address,
            port = t.Port,
            subid = t.Subid,
            sub_remarks = t.SubRemarks,
            current = t.IndexId == current
        }).ToList());
        return CliResponse.Success(data);
    }

    private static async Task<CliResponse> RouteListAsync()
    {
        var routings = await ConfigDbQuery.RoutingItems();
        var data = CliProtocolJson.SerializeToElement((routings ?? []).Select(t => new
        {
            id = t.Id,
            remarks = t.Remarks,
            is_active = t.IsActive,
            rule_num = t.RuleNum,
            enabled = t.Enabled
        }).ToList());
        return CliResponse.Success(data);
    }

    /// <summary>node.list params: {sub_id?, filter?} (spec §3 R2).</summary>
    private sealed class NodeListParams
    {
        public string? SubId { get; init; }
        public string? Filter { get; init; }
    }
}
