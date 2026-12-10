namespace v2rayN.LocalApi;

/// <summary>
/// R5 probe commands (cli-fork-spec §4): CRUD over fork-owned cliauto.json targets plus a
/// URL reachability probe through the current proxy. ServiceLib is only consumed through
/// public APIs (R2); the URL probe itself is fork-local (R3) because ServiceLib has no
/// arbitrary-URL probe entry point.
/// </summary>
public static class ProbeHandlers
{
    /// <summary>Successful probe: any HTTP response with 2xx/3xx status (cli-fork-spec §4.2).</summary>
    private const int HttpStatusMinOk = 200;
    private const int HttpStatusMaxOk = 399;
    private const int MaxTargets = 32;
    private const string Tag = "LocalApi.Probe";

    public static Task<CliResponse> ProbeListAsync() => Task.FromResult(ProbeList());

    private static CliResponse ProbeList()
    {
        var config = CliAutoConfigStore.Load();
        var data = CliProtocolJson.SerializeToElement(new ProbeListData
        {
            Targets = config.Targets.Select(t => new ProbeTargetItem
            {
                Id = t.Id,
                Remarks = t.Remarks,
                Url = t.Url,
                TimeoutMs = t.TimeoutMs,
                IsDefault = t.Id == config.DefaultTargetId
            }).ToList()
        });
        return CliResponse.Success(data);
    }

    public static async Task<CliResponse> ProbeAddAsync(JsonElement? parameters)
    {
        ProbeAddParams param;
        try
        {
            param = parameters is null
                ? throw new JsonException("missing params")
                : (parameters.Value.Deserialize<ProbeAddParams>(CliProtocolJson.Options)
                   ?? throw new JsonException("empty params"));
        }
        catch (JsonException)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        var url = param.Url?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        var config = CliAutoConfigStore.Load();
        if (config.Targets.Count >= MaxTargets)
        {
            return CliResponse.Fail(CliErrors.InternalError, CliMsgs.InternalError,
                CliProtocolJson.SerializeToElement(new { message = "too_many_probe_targets" }));
        }

        var item = new CliAutoTarget
        {
            Id = Utils.GetGuid(),
            Remarks = param.Remarks?.TrimEx() ?? string.Empty,
            Url = url,
            TimeoutMs = param.TimeoutMs is > 0 ? param.TimeoutMs.Value : 5000
        };
        config.Targets.Add(item);
        if (param.SetDefault == true || config.Targets.Count == 1)
        {
            config.DefaultTargetId = item.Id;
        }
        CliAutoConfigStore.Save(config);

        var data = CliProtocolJson.SerializeToElement(new
        {
            id = item.Id,
            remarks = item.Remarks,
            url = item.Url,
            timeout_ms = item.TimeoutMs,
            is_default = config.DefaultTargetId == item.Id
        });
        return await Task.FromResult(CliResponse.Success(data));
    }

    public static async Task<CliResponse> ProbeRemoveAsync(JsonElement? parameters)
    {
        var target = ParseTarget(parameters);
        if (target is null)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        var config = CliAutoConfigStore.Load();
        var resolved = ResolveTarget(config, target);
        if (resolved.Error == ResolveError.NotFound)
        {
            return CliResponse.Fail(CliErrors.TargetNotFound, CliMsgs.TargetNotFound);
        }
        if (resolved.Error == ResolveError.Ambiguous)
        {
            return CliResponse.Fail(CliErrors.TargetAmbiguous, CliMsgs.TargetAmbiguous);
        }

        var item = resolved.Target!;
        config.Targets.Remove(item);
        if (config.DefaultTargetId == item.Id)
        {
            config.DefaultTargetId = config.Targets.FirstOrDefault()?.Id;
        }
        CliAutoConfigStore.Save(config);

        var data = CliProtocolJson.SerializeToElement(new
        {
            id = item.Id,
            remarks = item.Remarks,
            removed = true
        });
        return await Task.FromResult(CliResponse.Success(data));
    }

    public static async Task<CliResponse> ProbeTestAsync(JsonElement? parameters)
    {
        ProbeTestParams param;
        try
        {
            param = parameters is null
                ? new ProbeTestParams()
                : (parameters.Value.Deserialize<ProbeTestParams>(CliProtocolJson.Options) ?? new ProbeTestParams());
        }
        catch (JsonException)
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        // Explicit url > target_id > default target (cli-fork-spec §4.2).
        var url = param.Url?.Trim();
        if (url.IsNullOrEmpty())
        {
            var config = CliAutoConfigStore.Load();
            CliAutoTarget? item = null;
            if (param.TargetId.IsNotEmpty())
            {
                var resolved = ResolveTarget(config, param.TargetId.Trim());
                if (resolved.Error == ResolveError.NotFound)
                {
                    return CliResponse.Fail(CliErrors.TargetNotFound, CliMsgs.TargetNotFound);
                }
                if (resolved.Error == ResolveError.Ambiguous)
                {
                    return CliResponse.Fail(CliErrors.TargetAmbiguous, CliMsgs.TargetAmbiguous);
                }
                item = resolved.Target;
            }
            else
            {
                item = config.Targets.FirstOrDefault(t => t.Id == config.DefaultTargetId)
                       ?? config.Targets.FirstOrDefault();
            }
            url = item?.Url;
        }

        if (url.IsNullOrEmpty())
        {
            return CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest);
        }

        var timeoutMs = param.TimeoutMs is > 0 ? param.TimeoutMs.Value : 5000;
        var result = await ProbeUrlAsync(url, timeoutMs);
        return CliResponse.Success(CliProtocolJson.SerializeToElement(result));
    }

    /// <summary>
    /// Probes one URL through the current socks inbound with Stopwatch timing.
    /// Connectivity verdict: HTTP response with 2xx/3xx status (cli-fork-spec §4.2).
    /// </summary>
    public static async Task<ProbeTestData> ProbeUrlAsync(string url, int timeoutMs)
    {
        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        var checkedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (socksPort <= 0)
        {
            return new ProbeTestData { Ok = false, Url = url, DelayMs = -1, CheckedAt = checkedAt, Error = "no_socks_inbound" };
        }

        try
        {
            using var handler = HttpClientHelper.CreateProxySocketsHttpHandler(socksPort, new());
            handler.ConnectTimeout = TimeSpan.FromMilliseconds(timeoutMs);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };

            var timer = Stopwatch.StartNew();
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            timer.Stop();

            var status = (int)response.StatusCode;
            var ok = status >= HttpStatusMinOk && status <= HttpStatusMaxOk;
            return new ProbeTestData
            {
                Ok = ok,
                Url = url,
                DelayMs = ok ? (int)timer.Elapsed.TotalMilliseconds : -1,
                HttpStatus = status,
                CheckedAt = checkedAt,
                Error = ok ? null : $"http_{status}"
            };
        }
        catch (OperationCanceledException)
        {
            return new ProbeTestData { Ok = false, Url = url, DelayMs = -1, CheckedAt = checkedAt, Error = "timeout" };
        }
        catch (Exception ex)
        {
            Logging.SaveLog(Tag, ex);
            return new ProbeTestData { Ok = false, Url = url, DelayMs = -1, CheckedAt = checkedAt, Error = ex.Message };
        }
    }

    /// <summary>id exact → remarks exact (multiple → ambiguous) → unique remarks substring.</summary>
    private static (ResolveError Error, CliAutoTarget? Target) ResolveTarget(CliAutoConfig config, string target)
    {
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

    private sealed class ProbeAddParams
    {
        public string? Url { get; init; }
        public string? Remarks { get; init; }
        public int? TimeoutMs { get; init; }
        public bool? SetDefault { get; init; }
    }

    private sealed class ProbeTestParams
    {
        public string? TargetId { get; init; }
        public string? Url { get; init; }
        public int? TimeoutMs { get; init; }
    }

    private sealed class TargetParams
    {
        public string? Target { get; init; }
    }
}
