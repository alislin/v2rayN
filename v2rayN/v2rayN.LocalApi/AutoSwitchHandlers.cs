namespace v2rayN.LocalApi;

/// <summary>Planner input row: one testable node with its Realping delay (from ProfileExManager).</summary>
public sealed record PlannerNode
{
    public string IndexId { get; init; } = string.Empty;
    public string Remarks { get; init; } = string.Empty;
    public int DelayMs { get; init; }
    public string ConfigType { get; init; } = string.Empty;
}

/// <summary>Planner output row: ordered candidate with preference flag (cli-fork-spec §4.3 step 4).</summary>
public sealed record PlannerCandidate
{
    public string IndexId { get; init; } = string.Empty;
    public string Remarks { get; init; } = string.Empty;
    public int DelayMs { get; init; }
    public bool Prefer { get; init; }
}

/// <summary>
/// Pure, offline candidate selection for auto.run (cli-fork-spec §4.3 step 4):
/// exclude non-testable/current → delay ascending → preferred remarks first → top N.
/// Static and side-effect free so it is fully unit-testable (R7).
/// </summary>
public static class AutoSwitchPlanner
{
    public static List<PlannerCandidate> SelectCandidates(
        IReadOnlyList<PlannerNode> nodes,
        string currentIndexId,
        IReadOnlyList<string> preferFilters,
        int topCount)
    {
        if (nodes.Count == 0 || topCount <= 0)
        {
            return [];
        }

        // Exclude custom configs and the active node: switching to them is meaningless.
        var testable = nodes
            .Where(t => t.IndexId != currentIndexId && t.ConfigType is not "custom" and not "Custom")
            .Where(t => t.DelayMs > 0) // Realping failure marker is -1; unreachable nodes cannot be candidates.
            .ToList();

        var preferFiltersLocal = preferFilters ?? [];
        IEnumerable<PlannerCandidate> ordered = testable
            .Select(t => new PlannerCandidate
            {
                IndexId = t.IndexId,
                Remarks = t.Remarks,
                DelayMs = t.DelayMs,
                Prefer = preferFiltersLocal.Any(f => f.IsNotEmpty()
                                                     && t.Remarks.Contains(f, StringComparison.OrdinalIgnoreCase))
            })
            // Prefer (true) first, then delay ascending, then remarks for a stable total order.
            .OrderByDescending(t => t.Prefer)
            .ThenBy(t => t.DelayMs)
            .ThenBy(t => t.Remarks, StringComparer.Ordinal);

        return ordered.Take(topCount).ToList();
    }
}

/// <summary>
/// R6 auto commands (cli-fork-spec §4): show/set policy on cliauto.json, and the
/// 5-step auto.run orchestration. Serialization via AutoRunGate (single slot → 2003).
/// All ServiceLib interaction stays on public APIs (R2): SpeedtestService.RunLoop(Realping)
/// for batch delay testing, WriteHandlers' own NodeSelect/SubUpdate for switching/updating.
/// </summary>
public sealed partial class AutoSwitchHandlers
{
    private const string Tag = "LocalApi.Auto";
    /// <summary>Hard ceiling for one auto.run, bounding the whole pipeline.</summary>
    private static readonly TimeSpan AutoRunTimeout = TimeSpan.FromSeconds(300);

    private readonly LocalApiOptions _options;
    private readonly LocalMutationGate _gate;
    private readonly WriteHandlers _write;

    public AutoSwitchHandlers(LocalApiOptions options, LocalMutationGate gate, WriteHandlers write)
    {
        _options = options;
        _gate = gate;
        _write = write;
    }

    public static Task<CliResponse> AutoShowAsync() => Task.FromResult(AutoShow());

    private static CliResponse AutoShow()
    {
        var config = CliAutoConfigStore.Load();
        return CliResponse.Success(CliProtocolJson.SerializeToElement(ToConfigData(config)));
    }

    public static Task<CliResponse> AutoSetAsync(JsonElement? parameters)
    {
        AutoSetParams param;
        try
        {
            param = parameters is null
                ? throw new JsonException("missing params")
                : (parameters.Value.Deserialize<AutoSetParams>(CliProtocolJson.Options)
                   ?? throw new JsonException("empty params"));
        }
        catch (JsonException)
        {
            return Task.FromResult(CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest));
        }

        var config = CliAutoConfigStore.Load();
        var auto = config.AutoSwitch;

        if (param.TopCount is > 0)
        {
            auto.TopCount = param.TopCount.Value;
        }
        if (param.UpdateSubFirst.HasValue)
        {
            auto.UpdateSubFirst = param.UpdateSubFirst.Value;
        }
        if (param.UseProxyForUpdate.HasValue)
        {
            auto.UseProxyForUpdate = param.UseProxyForUpdate.Value;
        }
        if (param.PreferAdd.IsNotEmpty())
        {
            var filter = param.PreferAdd.Trim();
            if (auto.PreferFilters.All(t => !string.Equals(t, filter, StringComparison.Ordinal)))
            {
                auto.PreferFilters.Add(filter);
            }
        }
        if (param.PreferRemove.IsNotEmpty())
        {
            auto.PreferFilters.RemoveAll(t => string.Equals(t, param.PreferRemove.Trim(), StringComparison.Ordinal));
        }
        if (param.DefaultTargetId.IsNotEmpty())
        {
            var resolved = ProbeHandlersResolveTarget(config, param.DefaultTargetId!.Trim());
            if (resolved.error == ResolveError.NotFound)
            {
                return Task.FromResult(CliResponse.Fail(CliErrors.TargetNotFound, CliMsgs.TargetNotFound));
            }
            if (resolved.error == ResolveError.Ambiguous)
            {
                return Task.FromResult(CliResponse.Fail(CliErrors.TargetAmbiguous, CliMsgs.TargetAmbiguous));
            }
            config.DefaultTargetId = resolved.target!.Id;
        }

        CliAutoConfigStore.Save(config);
        return Task.FromResult(CliResponse.Success(CliProtocolJson.SerializeToElement(ToConfigData(config))));
    }

    /// <summary>auto.set target resolution reuses probe target semantics; thin indirection for testability.</summary>
    private static (ResolveError error, CliAutoTarget? target) ProbeHandlersResolveTarget(CliAutoConfig config, string target)
    {
        // Mirrors ProbeHandlers.ResolveTarget; kept minimal by probing the loaded config directly.
        var byId = config.Targets.FirstOrDefault(t => t.Id == target);
        if (byId is not null)
        {
            return (ResolveError.None, byId);
        }
        var exact = config.Targets.Where(t => t.Remarks == target).ToList();
        if (exact.Count > 1)
        {
            return (ResolveError.Ambiguous, null);
        }
        if (exact.Count == 1)
        {
            return (ResolveError.None, exact[0]);
        }
        var contains = config.Targets.Where(t => t.Remarks?.Contains(target, StringComparison.Ordinal) == true).ToList();
        if (contains.Count > 1)
        {
            return (ResolveError.Ambiguous, null);
        }
        if (contains.Count == 1)
        {
            return (ResolveError.None, contains[0]);
        }
        return (ResolveError.NotFound, null);
    }

    private static AutoSwitchConfigData ToConfigData(CliAutoConfig config)
    {
        return new AutoSwitchConfigData
        {
            DefaultTargetId = config.DefaultTargetId,
            TopCount = config.AutoSwitch.TopCount,
            PreferFilters = [.. config.AutoSwitch.PreferFilters],
            UpdateSubFirst = config.AutoSwitch.UpdateSubFirst,
            UseProxyForUpdate = config.AutoSwitch.UseProxyForUpdate
        };
    }

    #region auto.run

    public async Task<CliResponse> AutoRunAsync(JsonElement? parameters)
    {
        AutoRunParams param;
        try
        {
            param = parameters is null
                ? new AutoRunParams()
                : (parameters.Value.Deserialize<AutoRunParams>(CliProtocolJson.Options) ?? new AutoRunParams());
        }
        catch (JsonException)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        // Single slot; concurrent auto.run → 2003 immediately (cli-fork-spec §6).
        if (!await _gate.AutoRunGate.WaitAsync(0))
        {
            return CliResponse.Fail(CliErrors.AutoRunInProgress, CliMsgs.AutoRunInProgress);
        }

        try
        {
            return await RunPipelineAsync(param);
        }
        finally
        {
            _gate.AutoRunGate.Release();
        }
    }

    private async Task<CliResponse> RunPipelineAsync(AutoRunParams param)
    {
        using var cts = new CancellationTokenSource(AutoRunTimeout);
        var ct = cts.Token;
        var config = CliAutoConfigStore.Load();

        var fromIndexId = ConfigState.Instance.Current.IndexId ?? string.Empty;
        var fromNode = default(AutoRunCandidateItem);
        try
        {
            var models = await ConfigDbQuery.ProfileModels(string.Empty, string.Empty) ?? [];
            var from = models.FirstOrDefault(t => t.IndexId == fromIndexId);
            if (from is not null)
            {
                fromNode = new AutoRunCandidateItem { IndexId = from.IndexId, Remarks = from.Remarks ?? string.Empty };
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}.FromNode", ex);
        }

        // Step 1: optional subscription update (failure does not abort; old nodes remain testable).
        SubUpdateData? subUpdateData = null;
        var update = param.Update ?? config.AutoSwitch.UpdateSubFirst;
        if (update)
        {
            var subParams = BuildSubUpdateParams(param.SubId, param.UseProxy ?? config.AutoSwitch.UseProxyForUpdate);
            var subResponse = await _write.SubUpdateAsync(subParams);
            subUpdateData = subResponse.Data is { } d
                ? DeserializeOrEmpty<SubUpdateData>(d)
                : new SubUpdateData();
        }

        // Probe target for this run: explicit url > target_id > stored default (same precedence as probe.test).
        var probeUrl = param.Url?.Trim();
        if (probeUrl.IsNullOrEmpty())
        {
            CliAutoTarget? target = null;
            if (param.TargetId.IsNotEmpty())
            {
                var resolved = ProbeHandlersResolveTarget(config, param.TargetId!.Trim());
                if (resolved.error == ResolveError.Ambiguous)
                {
                    return CliResponse.Fail(CliErrors.TargetAmbiguous, CliMsgs.TargetAmbiguous);
                }
                if (resolved.error == ResolveError.NotFound || resolved.target is null)
                {
                    return CliResponse.Fail(CliErrors.TargetNotFound, CliMsgs.TargetNotFound);
                }
                target = resolved.target;
            }
            else
            {
                target = config.Targets.FirstOrDefault(t => t.Id == config.DefaultTargetId)
                         ?? config.Targets.FirstOrDefault();
            }
            probeUrl = target?.Url;
        }
        if (probeUrl.IsNullOrEmpty())
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        // Step 2: probe the current node; if it already reaches the target, do nothing.
        var currentProbe = await ProbeHandlers.ProbeUrlAsync(probeUrl, 5000);
        if (currentProbe.Ok)
        {
            return CliResponse.Success(CliProtocolJson.SerializeToElement(new AutoRunData
            {
                Switched = false,
                SubUpdate = subUpdateData,
                CurrentProbe = currentProbe
            }));
        }

        // Dry run: report what would happen without touching the active node.
        if (param.DryRun == true)
        {
            var (dryCandidates, dryRealping) = await TestDelaysAndPlanAsync(param, config, fromIndexId, ct);
            return CliResponse.Success(CliProtocolJson.SerializeToElement(new AutoRunData
            {
                Switched = false,
                SubUpdate = subUpdateData,
                CurrentProbe = currentProbe,
                Realping = dryRealping,
                Candidates = dryCandidates,
                FromNode = fromNode,
                Error = "dry_run"
            }));
        }

        // Step 3 + 4: Realping batch over candidates, then planner top-N.
        var (candidates, realping) = await TestDelaysAndPlanAsync(param, config, fromIndexId, ct);
        if (candidates.Count == 0)
        {
            return CliResponse.Success(CliProtocolJson.SerializeToElement(new AutoRunData
            {
                Switched = false,
                SubUpdate = subUpdateData,
                CurrentProbe = currentProbe,
                Realping = realping,
                FromNode = fromNode,
                Error = "no_candidate"
            }));
        }

        // Step 5: switch + verify one by one; stop at first success.
        AutoRunCandidateItem? verified = null;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var select = await _write.NodeSelectAsync(CliProtocolJson.SerializeToElement(new TargetParams { Target = candidate.IndexId }));
            if (!select.Ok)
            {
                Logging.SaveLog($"{Tag}.Select {candidate.Remarks} failed: {select.Msg}");
                continue;
            }

            var verify = await ProbeHandlers.ProbeUrlAsync(probeUrl, 5000);
            if (verify.Ok)
            {
                verified = new AutoRunCandidateItem
                {
                    IndexId = candidate.IndexId,
                    Remarks = candidate.Remarks,
                    DelayMs = verify.DelayMs > 0 ? verify.DelayMs : candidate.DelayMs,
                    Prefer = candidate.Prefer
                };
                break;
            }

            Logging.SaveLog($"{Tag}.Verify {candidate.Remarks} failed: {verify.Error}");
        }

        // All candidates failed the final probe → back to the original node.
        if (verified is null && fromIndexId.IsNotEmpty())
        {
            await _write.NodeSelectAsync(CliProtocolJson.SerializeToElement(new TargetParams { Target = fromIndexId }));
        }

        return CliResponse.Success(CliProtocolJson.SerializeToElement(new AutoRunData
        {
            Switched = verified is not null,
            SubUpdate = subUpdateData,
            CurrentProbe = currentProbe,
            Realping = realping,
            Candidates = candidates,
            Verified = verified,
            FromNode = fromNode,
            Error = verified is null ? "all_candidates_failed" : null
        }));
    }

    /// <summary>Step 3 + 4: Realping batch delay test over all testable nodes, then planner top-N.</summary>
    private async Task<(List<AutoRunCandidateItem> Candidates, RealpingSummary Summary)> TestDelaysAndPlanAsync(
        AutoRunParams param, CliAutoConfig config, string currentIndexId, CancellationToken ct)
    {
        var models = await ConfigDbQuery.ProfileModels(string.Empty, string.Empty) ?? [];
        var profiles = await ConfigDbQuery.ProfileItems(string.Empty) ?? [];

        // ProfileItem rows drive SpeedtestService; models carry sub remarks for reporting.
        var selecteds = profiles
            .Where(t => t.IndexId.IsNotEmpty() && t.ConfigType != EConfigType.Custom)
            .Where(t => t.ConfigType.IsComplexType() || t.Port > 0)
            .ToList();

        if (selecteds.Count == 0)
        {
            return ([], new RealpingSummary());
        }

        // Fresh instance, same public pipeline the GUI uses (R4). Results land in ProfileExManager.
        var speedtest = new SpeedtestService(ConfigState.Instance.Current, async _ => await Task.CompletedTask);
        await speedtest.RunLoop(ESpeedActionType.Realping, selecteds, ct);

        var delayMap = (await ProfileExManager.Instance.GetProfileExs())
            .Where(t => t.IndexId.IsNotEmpty())
            .ToDictionary(t => t.IndexId, t => t.Delay);

        var prefers = param.Prefers ?? config.AutoSwitch.PreferFilters;
        var topCount = param.Top ?? config.AutoSwitch.TopCount;

        var nodes = models.Select(t => new PlannerNode
        {
            IndexId = t.IndexId ?? string.Empty,
            Remarks = t.Remarks ?? string.Empty,
            DelayMs = delayMap.GetValueOrDefault(t.IndexId ?? string.Empty, -1),
            ConfigType = t.ConfigType.ToString()
        }).ToList();

        var candidates = AutoSwitchPlanner.SelectCandidates(nodes, currentIndexId, prefers, topCount)
            .Select(t => new AutoRunCandidateItem
            {
                IndexId = t.IndexId,
                Remarks = t.Remarks,
                DelayMs = t.DelayMs,
                Prefer = t.Prefer
            }).ToList();

        var summary = new RealpingSummary
        {
            Tested = selecteds.Count,
            Reachable = nodes.Count(t => t.DelayMs > 0)
        };
        return (candidates, summary);
    }

    private static JsonElement BuildSubUpdateParams(string? subId, bool useProxy)
    {
        var parameters = new Dictionary<string, JsonElement>();
        if (subId.IsNotEmpty())
        {
            parameters["sub_id"] = JsonSerializer.SerializeToElement(subId, CliProtocolJson.Options);
        }
        if (useProxy)
        {
            parameters["use_proxy"] = JsonSerializer.SerializeToElement(true, CliProtocolJson.Options);
        }
        return parameters.Count == 0
            ? JsonSerializer.SerializeToElement(new { }, CliProtocolJson.Options)
            : JsonSerializer.SerializeToElement(parameters, CliProtocolJson.Options);
    }

    private static T DeserializeOrEmpty<T>(JsonElement element) where T : new()
    {
        try
        {
            return element.Deserialize<T>(CliProtocolJson.Options) ?? new T();
        }
        catch (JsonException)
        {
            return new T();
        }
    }

    private sealed class AutoRunParams
    {
        public string? SubId { get; init; }
        public string? TargetId { get; init; }
        public string? Url { get; init; }
        public int? Top { get; init; }
        public List<string>? Prefers { get; init; }
        public bool? Update { get; init; }
        public bool? UseProxy { get; init; }
        public bool? DryRun { get; init; }
    }

    private sealed class AutoSetParams
    {
        public string? DefaultTargetId { get; init; }
        public int? TopCount { get; init; }
        public string? PreferAdd { get; init; }
        public string? PreferRemove { get; init; }
        public bool? UpdateSubFirst { get; init; }
        public bool? UseProxyForUpdate { get; init; }
    }

    private sealed class TargetParams
    {
        public string? Target { get; init; }
    }

    #endregion auto.run
}
