using ServiceLib.Events;
using ServiceLib.ViewModels;

namespace v2rayN.LocalApi;

/// <summary>
/// R1–R4 write commands (spec §3, §5, §6). All handlers run on the thread pool and touch
/// ViewModel Reactive state only through host-injected RunOnUiThread dispatches.
/// </summary>
public sealed partial class WriteHandlers
{
    private const int SubUpdateTimeoutSeconds = 120;
    private const int SysProxyPollMilliseconds = 200;

    private readonly LocalApiOptions _options;
    private readonly LocalMutationGate _gate;

    public WriteHandlers(LocalApiOptions options, LocalMutationGate gate)
    {
        _options = options;
        _gate = gate;
    }

    private async Task OnUiThreadAsync(Func<Task> action)
    {
        var dispatch = _options.RunOnUiThread;
        if (dispatch is null)
        {
            // No UI (harness / headless): ViewModel refreshes are skipped entirely —
            // constructing ReactiveUI VMs without the host's RxAppBuilder is not safe.
            return;
        }
        await dispatch(action);
    }

    #region R1 sub.update

    public async Task<CliResponse> SubUpdateAsync(JsonElement? parameters)
    {
        SubUpdateParams param;
        try
        {
            param = parameters is null
                ? new SubUpdateParams()
                : (parameters.Value.Deserialize<SubUpdateParams>(CliProtocolJson.Options) ?? new SubUpdateParams());
        }
        catch (JsonException)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        var config = ConfigState.Instance.Current;

        // Explicit sub_id must exist (spec §4: 3001).
        SubItem? subItem = null;
        if (param.SubId.IsNotEmpty())
        {
            subItem = await ConfigDbQuery.GetSubItem(param.SubId);
            if (subItem is null)
            {
                return CliResponse.Fail(CliErrors.TargetNotFound, CliMsgs.TargetNotFound);
            }
        }

        // Single slot; concurrent update → 2002 immediately (spec §5).
        if (!await _gate.SubUpdateGate.WaitAsync(0))
        {
            return CliResponse.Fail(CliErrors.UpdateInProgress, CliMsgs.UpdateInProgress);
        }

        try
        {
            var useProxy = param.UseProxy == true;

            // Per-sub node counts BEFORE the update (spec §3 R1 result rows).
            var subsBefore = await ConfigDbQuery.SubItems() ?? [];
            var effectiveBefore = param.SubId.IsNotEmpty()
                ? subsBefore.Where(t => t.Id == param.SubId).ToList()
                : subsBefore.Where(t => t.Enabled).ToList();
            var beforeCounts = new Dictionary<string, int>();
            foreach (var sub in effectiveBefore)
            {
                var items = await ConfigDbQuery.ProfileItems(sub.Id);
                beforeCounts[sub.Id] = items?.Count ?? 0;
            }

            var results = new List<SubUpdateResultItem>();
            // Best-effort ceiling only (callback granularity): the CTS fires between progress
            // callbacks; a subscription stuck inside DownloadAllSubscriptions (no callbacks)
            // is bounded by the HTTP layer's own timeout instead (see spec §3).
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(SubUpdateTimeoutSeconds));
            var cancellationToken = cts.Token;

            var handler = new SubscriptionHandler(config, useProxy, async (success, msg) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                CollectProgress(results, msg);
                await Task.CompletedTask;
            });

            try
            {
                await Task.Run(() => handler.UpdateProcess(param.SubId), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // 120s ceiling exceeded → 3003 with the partial results (spec §3 R1).
                // Light-touch id/count backfill so partial rows are not all empty values.
                await BackfillPartialRowsAsync(param.SubId, beforeCounts, results);
                var partial = CliResponse.Fail(CliErrors.SubUpdateFailed, CliMsgs.SubUpdateFailed,
                    CliProtocolJson.SerializeToElement(new SubUpdateData { Results = Snapshot(results) }));
                await PublishReloadAsync();
                return partial;
            }

            // Result rows for subscriptions that produced no progress line (e.g. no valid
            // subscriptions at all) so the CLI always gets a usable summary.
            await EnsureResultRowsAsync(param.SubId, beforeCounts, results);

            await PublishReloadAsync();

            var ok = results.Count > 0 && results.All(t => t.Ok);
            if (!ok)
            {
                return CliResponse.Fail(CliErrors.SubUpdateFailed, CliMsgs.SubUpdateFailed,
                    CliProtocolJson.SerializeToElement(new SubUpdateData { Results = Snapshot(results) }));
            }

            return CliResponse.Success(
                CliProtocolJson.SerializeToElement(new SubUpdateData { Results = Snapshot(results) }));
        }
        finally
        {
            _gate.SubUpdateGate.Release();
        }
    }

    private void CollectProgress(List<SubUpdateResultItem> results, string msg)
    {
        try
        {
            // Per-subscription lines look like "[remarks->]message" (SubscriptionHandler emits
            // $"{item.Remarks}->" prefixes). Global start/end lines carry no prefix and are ignored.
            var arrow = msg.IndexOf("->", StringComparison.Ordinal);
            if (arrow < 0)
            {
                return;
            }
            var remarks = msg[..arrow];
            var source = msg[(arrow + 2)..];

            var terminal =
                source.Contains(ResUI.MsgGetSubscriptionSuccessfully, StringComparison.Ordinal) ||
                source.Contains(ResUI.MsgFailedImportSubscription, StringComparison.Ordinal) ||
                source.Contains(ResUI.MsgSubscriptionDecodingFailed, StringComparison.Ordinal) ||
                source.Contains(ResUI.MsgUpdateSubscriptionEnd, StringComparison.Ordinal);
            if (!terminal)
            {
                return; // Not a terminal progress line; ignore.
            }

            var failed = source.Contains(ResUI.MsgFailedImportSubscription, StringComparison.Ordinal)
                         || source.Contains(ResUI.MsgSubscriptionDecodingFailed, StringComparison.Ordinal);
            lock (results)
            {
                results.Add(new SubUpdateResultItem
                {
                    SubId = string.Empty, // Filled in EnsureResultRowsAsync (progress lines carry remarks, not ids).
                    Remarks = remarks,
                    Ok = !failed,
                    NodeCount = 0,
                    BeforeCount = 0,
                    Msg = source
                });
            }
        }
        catch
        {
            // Progress parsing must never break the update.
        }
    }

    private async Task EnsureResultRowsAsync(string? subId, Dictionary<string, int> beforeCounts, List<SubUpdateResultItem> results)
    {
        // Determine actual per-sub node counts from the DB (progress lines carry no counts).
        var subs = await ConfigDbQuery.SubItems() ?? [];
        var effective = subId.IsNotEmpty()
            ? subs.Where(t => t.Id == subId).ToList()
            : subs.Where(t => t.Enabled).ToList();

        // Async work happens outside the lock; the list update below stays synchronous.
        var counts = new Dictionary<string, int>();
        foreach (var sub in effective)
        {
            var items = await ConfigDbQuery.ProfileItems(sub.Id);
            counts[sub.Id] = items?.Count ?? 0;
        }

        List<SubUpdateResultItem> snapshot;
        lock (results)
        {
            var known = results.Where(t => !string.IsNullOrEmpty(t.Remarks)).Select(t => t.Remarks).ToHashSet();
            foreach (var sub in effective)
            {
                if (!known.Contains(sub.Remarks))
                {
                    results.Add(new SubUpdateResultItem
                    {
                        SubId = sub.Id,
                        Remarks = sub.Remarks,
                        Ok = false,
                        NodeCount = counts.GetValueOrDefault(sub.Id),
                        BeforeCount = beforeCounts.GetValueOrDefault(sub.Id),
                        Msg = "no_result"
                    });
                }
            }
            snapshot = results.ToList();
        }

        AttachIdsAndCounts(subs, subId, beforeCounts, counts, snapshot);

        lock (results)
        {
            results.Clear();
            results.AddRange(snapshot);
        }
    }

    /// <summary>
    /// Timeout-path backfill: fill ids/counts for rows the progress callback already produced,
    /// without inventing rows for subscriptions the run never reached.
    /// </summary>
    private async Task BackfillPartialRowsAsync(string? subId, Dictionary<string, int> beforeCounts, List<SubUpdateResultItem> results)
    {
        List<SubUpdateResultItem> snapshot;
        lock (results)
        {
            snapshot = results.ToList();
        }
        if (snapshot.Count == 0)
        {
            return;
        }

        var subs = await ConfigDbQuery.SubItems() ?? [];
        var counts = new Dictionary<string, int>();
        foreach (var sub in subs)
        {
            var items = await ConfigDbQuery.ProfileItems(sub.Id);
            counts[sub.Id] = items?.Count ?? 0;
        }

        AttachIdsAndCounts(subs, subId, beforeCounts, counts, snapshot);

        lock (results)
        {
            results.Clear();
            results.AddRange(snapshot);
        }
    }

    /// <summary>Shared id-matching: progress rows carry remarks only; map remarks → sub id and per-sub counts.</summary>
    private static void AttachIdsAndCounts(
        List<SubItem> subs, string? subId, Dictionary<string, int> beforeCounts, Dictionary<string, int> counts, List<SubUpdateResultItem> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var match = subs.FirstOrDefault(t => t.Remarks == row.Remarks);
            var id = row.SubId.IsNotEmpty() ? row.SubId : match?.Id ?? subId ?? string.Empty;
            rows[i] = row with
            {
                SubId = id,
                NodeCount = counts.GetValueOrDefault(id, row.NodeCount),
                BeforeCount = beforeCounts.GetValueOrDefault(id, row.BeforeCount)
            };
        }
    }

    private static List<SubUpdateResultItem> Snapshot(List<SubUpdateResultItem> results)
    {
        lock (results)
        {
            return results.ToList();
        }
    }

    private async Task PublishReloadAsync()
    {
        try
        {
            await OnUiThreadAsync(async () =>
            {
                // StatusBarViewModel is the process-wide singleton whose ReloadRequested channel
                // MainWindowViewModel subscribes (MainWindowViewModel.Instance property binds it),
                // so publishing here triggers the same Reload chain as the GUI refresh menu.
                // ProfilesViewModel.ReloadRequested is an instance channel held inside the GUI's
                // MainWindowViewModel and is unreachable from process-level code.
                StatusBarViewModel.Instance.ReloadRequested.Publish();
                await Task.CompletedTask;
            });
        }
        catch (Exception ex)
        {
            Logging.SaveLog("LocalApi.PublishReload", ex);
        }
    }

    #endregion R1 sub.update

    #region R2 node.select

    public async Task<CliResponse> NodeSelectAsync(JsonElement? parameters)
    {
        var target = ParseTarget(parameters);
        if (target is null)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        if (!await AcquireMainGateAsync())
        {
            return CliResponse.Fail(CliErrors.Busy, CliMsgs.Busy);
        }

        try
        {
            var models = await ConfigDbQuery.ProfileModels(string.Empty, string.Empty) ?? [];
            var resolved = TargetResolver.ResolveNode(target, models);
            if (resolved.Error == ResolveError.NotFound)
            {
                return CliResponse.Fail(CliErrors.TargetNotFound, CliMsgs.TargetNotFound);
            }
            if (resolved.Error == ResolveError.Ambiguous)
            {
                return CliResponse.Fail(CliErrors.TargetAmbiguous, CliMsgs.TargetAmbiguous);
            }

            var node = resolved.Model!;
            var current = ConfigState.Instance.Current.IndexId;

            // Selecting the active node deliberately skips the core reload (spec §3 R2).
            if (node.IndexId == current)
            {
                return CliResponse.Success(CliProtocolJson.SerializeToElement(new
                {
                    index_id = node.IndexId,
                    remarks = node.Remarks,
                    changed = false
                }));
            }

            if (await ConfigTextHandler.SetDefaultServerIndex(node.IndexId) != 0)
            {
                return CliResponse.Fail(CliErrors.InternalError, CliMsgs.InternalError,
                    CliProtocolJson.SerializeToElement(new { message = "set_default_server_failed" }));
            }

            await OnUiThreadAsync(async () =>
            {
                StatusBarViewModel.Instance.ReloadRequested.Publish();
                await StatusBarViewModel.Instance.RefreshServersBiz();
            });

            return CliResponse.Success(CliProtocolJson.SerializeToElement(new
            {
                index_id = node.IndexId,
                remarks = node.Remarks,
                changed = true
            }));
        }
        finally
        {
            _gate.MainGate.Release();
        }
    }

    #endregion R2 node.select

    #region R3 route.set

    public async Task<CliResponse> RouteSetAsync(JsonElement? parameters)
    {
        var target = ParseTarget(parameters);
        if (target is null)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        if (!await AcquireMainGateAsync())
        {
            return CliResponse.Fail(CliErrors.Busy, CliMsgs.Busy);
        }

        try
        {
            var routings = await ConfigDbQuery.RoutingItems() ?? [];
            var resolved = TargetResolver.ResolveRouting(target, routings);
            if (resolved.Error == ResolveError.NotFound)
            {
                return CliResponse.Fail(CliErrors.TargetNotFound, CliMsgs.TargetNotFound);
            }
            if (resolved.Error == ResolveError.Ambiguous)
            {
                return CliResponse.Fail(CliErrors.TargetAmbiguous, CliMsgs.TargetAmbiguous);
            }

            var item = resolved.Routing!;
            var active = routings.FirstOrDefault(t => t.IsActive);

            // Target already active → changed:false without a DB rewrite (spec §3 R3).
            if (active is not null && active.Id == item.Id)
            {
                return CliResponse.Success(CliProtocolJson.SerializeToElement(new
                {
                    id = item.Id,
                    remarks = item.Remarks,
                    changed = false
                }));
            }

            if (await ConfigDbHandler.SetDefaultRouting(item) != 0)
            {
                return CliResponse.Fail(CliErrors.InternalError, CliMsgs.InternalError,
                    CliProtocolJson.SerializeToElement(new { message = "set_default_routing_failed" }));
            }

            await OnUiThreadAsync(async () =>
            {
                await StatusBarViewModel.Instance.RefreshRoutingsMenu();
            });

            return CliResponse.Success(CliProtocolJson.SerializeToElement(new
            {
                id = item.Id,
                remarks = item.Remarks,
                changed = true
            }));
        }
        finally
        {
            _gate.MainGate.Release();
        }
    }

    #endregion R3 route.set

    #region R4 sysproxy.set

    public async Task<CliResponse> SysProxySetAsync(JsonElement? parameters)
    {
        string? typeToken;
        int typeValue;
        try
        {
            var param = parameters is null
                ? throw new JsonException("missing params")
                : parameters.Value.Deserialize<SysProxyParams>(CliProtocolJson.Options);
            typeToken = param?.Type;
            if (typeToken is null || !SysProxyTokens.TryGetTypeValue(typeToken, out typeValue))
            {
                return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
            }
        }
        catch (JsonException)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        var config = ConfigState.Instance.Current;
        var currentType = (int)config.SystemProxyItem.SysProxyType;

        // Same-value request: GUI's SetListenerType early-returns, so we mirror that and
        // skip Publish entirely to avoid the SaveConfig side effect (contract note).
        if (currentType == typeValue)
        {
            return CliResponse.Success(CliProtocolJson.SerializeToElement(new
            {
                type = SysProxyTokens.TokenForTypeValue(currentType),
                changed = false
            }));
        }

        var requestedType = (ESysProxyType)typeValue;
        var target = typeToken;

        // Publish on the UI thread when a host dispatcher exists (tray menu parity); without
        // a UI (harness) publish directly — EventChannel.Publish is thread-safe and the
        // subscriber side does its own ObserveOn (spec §3 R4). A dispatcher failure (host
        // exit race) degrades to direct publish instead of bubbling up as 5000.
        try
        {
            await OnUiThreadAsync(async () =>
            {
                AppEvents.SysProxyChangeRequested.Publish(requestedType);
                await Task.CompletedTask;
            });
            if (_options.RunOnUiThread is null)
            {
                AppEvents.SysProxyChangeRequested.Publish(requestedType);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("LocalApi.SysProxyPublish", ex);
            AppEvents.SysProxyChangeRequested.Publish(requestedType);
        }

        // Echo confirmation: poll the config value the handler actually writes (contract note).
        var deadline = DateTimeOffset.UtcNow.AddSeconds(_options.SysProxyConfirmTimeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(SysProxyPollMilliseconds);
            if ((int)ConfigState.Instance.Current.SystemProxyItem.SysProxyType == typeValue)
            {
                return CliResponse.Success(CliProtocolJson.SerializeToElement(new
                {
                    type = target,
                    changed = true
                }));
            }
        }

        return CliResponse.Fail(CliErrors.SysProxyApplyTimeout, CliMsgs.SysProxyApplyTimeout);
    }

    #endregion R4 sysproxy.set

    #region Shared helpers

    private async Task<bool> AcquireMainGateAsync()
    {
        return await _gate.MainGate.WaitAsync(TimeSpan.FromSeconds(_options.GateTimeoutSeconds));
    }

    private static string? ParseTarget(JsonElement? parameters)
    {
        if (parameters is null)
        {
            return null;
        }
        try
        {
            var param = parameters.Value.Deserialize<TargetParams>(CliProtocolJson.Options);
            return string.IsNullOrWhiteSpace(param?.Target) ? null : param.Target.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    #endregion Shared helpers

    private sealed class SubUpdateParams
    {
        public string? SubId { get; init; }
        public bool? UseProxy { get; init; }
    }

    private sealed class SysProxyParams
    {
        public string? Type { get; init; }
    }

    private sealed class TargetParams
    {
        public string? Target { get; init; }
    }
}
