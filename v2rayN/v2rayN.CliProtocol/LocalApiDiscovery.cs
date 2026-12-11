namespace v2rayN.CliProtocol;

/// <summary>
/// guiConfigs/localapi.json discovery file model (spec §2). snake_case keys via CliProtocolJson.
/// </summary>
public sealed record LocalApiDiscoveryInfo
{
    public int V { get; init; } = CliCommands.Version;
    public int Port { get; init; }
    public string Token { get; init; } = string.Empty;
    public int Pid { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
}

/// <summary>Discovery file locate / load / save / pid check (spec §2).</summary>
public static class LocalApiDiscovery
{
    public const string FileName = "localapi.json";

    /// <summary>
    /// Candidate discovery-file locations in resolution order (spec §2): CLI exe dir
    /// guiConfigs → current working dir guiConfigs → %LOCALAPPDATA%\v2rayN\guiConfigs.
    /// Empty entries (no %LOCALAPPDATA%) are filtered out. Single source of truth for
    /// FindDiscoveryFile(null) and for the CLI's "searched:" diagnostics.
    /// </summary>
    public static IReadOnlyList<string> GetCandidatePaths()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Path.Combine(AppContext.BaseDirectory, "guiConfigs", FileName),
            Path.Combine(Directory.GetCurrentDirectory(), "guiConfigs", FileName),
            string.IsNullOrEmpty(localAppData) ? string.Empty : Path.Combine(localAppData, "v2rayN", "guiConfigs", FileName)
        }
        .Where(path => path.Length > 0)
        .ToList();
    }

    /// <summary>
    /// Resolution order (spec §2): explicit --config path → GetCandidatePaths().
    /// An explicit path is terminal: missing file means "GUI not running".
    /// Returns the first existing file path, or null.
    /// </summary>
    public static string? FindDiscoveryFile(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        return GetCandidatePaths().FirstOrDefault(File.Exists);
    }

    public static LocalApiDiscoveryInfo? TryLoad(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<LocalApiDiscoveryInfo>(File.ReadAllText(path), CliProtocolJson.Options);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string path, LocalApiDiscoveryInfo info)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(path, JsonSerializer.Serialize(info, CliProtocolJson.Options));
    }

    public static void Delete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort: the file is gone on next start anyway.
        }
    }

    public static bool IsPidAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
