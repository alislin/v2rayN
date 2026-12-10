namespace v2rayN.LocalApi;

/// <summary>
/// Probe target entry persisted in guiConfigs/cliauto.json (cli-fork-spec §5).
/// Fork-owned model; deliberately not part of ServiceLib config (R6).
/// </summary>
public sealed class CliAutoTarget
{
    public string Id { get; set; } = string.Empty;
    public string Remarks { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public int TimeoutMs { get; set; } = 5000;
}

/// <summary>
/// Auto-switch policy persisted in guiConfigs/cliauto.json.
/// </summary>
public sealed class CliAutoSwitch
{
    public int TopCount { get; set; } = 3;
    public List<string> PreferFilters { get; set; } = [];
    public bool UpdateSubFirst { get; set; } = true;
    public bool UseProxyForUpdate { get; set; }
}

/// <summary>Root document of guiConfigs/cliauto.json.</summary>
public sealed class CliAutoConfig
{
    public List<CliAutoTarget> Targets { get; set; } = [];
    public string? DefaultTargetId { get; set; }
    public CliAutoSwitch AutoSwitch { get; set; } = new();
}

/// <summary>
/// Load/save for guiConfigs/cliauto.json. Fork-owned storage: ServiceLib config is never
/// touched (cli-fork-spec R6). First access materializes the file with one built-in target
/// (generate_204), mirroring how ConfigTextHandler fills missing defaults.
/// All reads/writes are serialized by a process-wide lock.
/// </summary>
public static class CliAutoConfigStore
{
    private const string FileName = "cliauto.json";
    private const string Tag = "CliAutoConfigStore";
    private static readonly Lock _lock = new();

    /// <summary>Default probe URL: lightweight 204 endpoint, same intent as SpeedPingTestUrl defaults (v4: Google).</summary>
    public const string DefaultProbeUrl = "https://www.google.com/generate_204";

    /// <summary>Pre-v4 default; only the built-in target still carrying it is migrated on load.</summary>
    public const string LegacyProbeUrl = "https://www.gstatic.com/generate_204";

    public const string DefaultTargetRemarks = "默认探测";

    public static string FilePath => Utils.GetConfigPath(FileName);

    /// <summary>Loads the config, creating the file with defaults on first access. Never returns null.</summary>
    public static CliAutoConfig Load()
    {
        lock (_lock)
        {
            var path = FilePath;
            CliAutoConfig? config = null;
            try
            {
                var text = EmbedUtils.LoadResource(path);
                if (text.IsNotEmpty())
                {
                    config = JsonUtils.Deserialize<CliAutoConfig>(text);
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{Tag}.Load", ex);
            }

            config ??= new CliAutoConfig();
            Normalize(config);

            // v4 (cli-fork-spec §5): one-shot migration of the built-in default probe URL.
            // Idempotent — an already-migrated file changes nothing here.
            var migrated = MigrateLegacyDefault(config);

            // First access (or damaged file): persist defaults so probe.list always has a target.
            if (config.Targets.Count == 0)
            {
                config.Targets.Add(new CliAutoTarget
                {
                    Id = Utils.GetGuid(),
                    Remarks = DefaultTargetRemarks,
                    Url = DefaultProbeUrl,
                    TimeoutMs = 5000
                });
                config.DefaultTargetId = config.Targets[0].Id;
                SaveCore(config, path);
            }
            else if (migrated)
            {
                SaveCore(config, path);
            }

            return config;
        }
    }

    public static void Save(CliAutoConfig config)
    {
        lock (_lock)
        {
            Normalize(config);
            SaveCore(config, FilePath);
        }
    }

    /// <summary>Missing-field repair so stale/partial files stay usable.</summary>
    private static void Normalize(CliAutoConfig config)
    {
        config.Targets ??= [];
        config.AutoSwitch ??= new CliAutoSwitch();
        config.AutoSwitch.PreferFilters ??= [];
        if (config.AutoSwitch.TopCount <= 0)
        {
            config.AutoSwitch.TopCount = 3;
        }
        foreach (var target in config.Targets)
        {
            if (target.Id.IsNullOrEmpty())
            {
                target.Id = Utils.GetGuid();
            }
            if (target.TimeoutMs <= 0)
            {
                target.TimeoutMs = 5000;
            }
        }

        // Default must point at an existing target.
        if (config.DefaultTargetId.IsNullOrEmpty()
            || config.Targets.All(t => t.Id != config.DefaultTargetId))
        {
            config.DefaultTargetId = config.Targets.FirstOrDefault()?.Id;
        }
    }

    /// <summary>
    /// v4 (cli-fork-spec §5): move the built-in target from the legacy gstatic default to the
    /// Google endpoint. Only an exact legacy URL on the built-in remarks is rewritten —
    /// targets created by the user are never touched, even when they reuse the same URL.
    /// Returns true when something changed (so Load can persist the migration right away).
    /// </summary>
    private static bool MigrateLegacyDefault(CliAutoConfig config)
    {
        var changed = false;
        foreach (var target in config.Targets)
        {
            if (string.Equals(target.Url, LegacyProbeUrl, StringComparison.Ordinal)
                && string.Equals(target.Remarks, DefaultTargetRemarks, StringComparison.Ordinal))
            {
                target.Url = DefaultProbeUrl;
                changed = true;
            }
        }
        return changed;
    }

    private static void SaveCore(CliAutoConfig config, string path)
    {
        try
        {
            File.WriteAllText(path, JsonUtils.Serialize(config, true, false));
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{Tag}.Save", ex);
        }
    }
}
