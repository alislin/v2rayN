namespace v2rayN.CliProtocol;

/// <summary>
/// Pure PATH-entry helpers for the local `v2rayn-cli path add/show` commands
/// (cli-fork-spec §4.5): raw splitting, entry normalization (spaces + trailing
/// separators, case-insensitive comparison) and appending. BCL only so the
/// CliProtocol dependency whitelist stays clean and the tests can cover them;
/// the Windows side effects (registry write, WM_SETTINGCHANGE) live in the CLI.
/// </summary>
public static class PathEntry
{
    /// <summary>User PATH registry value under HKCU\Environment.</summary>
    public const string UserPathValueName = "Path";

    /// <summary>
    /// Split a raw PATH string into entries. Empty / whitespace-only entries are dropped;
    /// every other entry is trimmed but otherwise kept verbatim (%VAR% stays unexpanded).
    /// </summary>
    public static List<string> Split(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return [];
        }
        return rawPath
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    /// <summary>
    /// Normalize one entry for comparison: trim surrounding spaces and drop trailing
    /// separators (both `\` and `/`). An entry made only of separators normalizes to "".
    /// </summary>
    public static string Normalize(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return string.Empty;
        }
        return entry.Trim().TrimEnd('\\', '/');
    }

    /// <summary>
    /// Containment decision: same-directory check is case-insensitive, ignores trailing
    /// separators and treats interior `\`/`/` as equivalent (Windows filesystem semantics).
    /// A prefix alone must NOT match (`C:\tools` ≠ `C:\tools\v2rayN`); empty entries never
    /// match anything.
    /// </summary>
    public static bool Contains(IEnumerable<string?> entries, string directory)
    {
        return entries.Any(entry => SameDirectory(entry, directory));
    }

    /// <summary>Containment over a raw PATH string (split then Contains).</summary>
    public static bool IsContained(string? rawPath, string directory)
    {
        return Contains(Split(rawPath), directory);
    }

    /// <summary>
    /// Return a new raw PATH with <paramref name="directory"/> appended. Idempotent: when the
    /// directory is already present the original text is returned untouched; existing entries
    /// (including %VAR% segments) are never rewritten.
    /// </summary>
    public static string AppendEntry(string? rawPath, string directory)
    {
        if (IsContained(rawPath, directory))
        {
            return rawPath ?? string.Empty;
        }

        var dir = Normalize(directory);
        if (dir.Length == 0)
        {
            return rawPath ?? string.Empty;
        }

        var trimmed = rawPath?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return dir;
        }
        return trimmed.TrimEnd(';') + ";" + dir;
    }

    private static bool SameDirectory(string? a, string? b)
    {
        // Interior separators: on Windows `\` and `/` are filesystem-equivalent, so a
        // forward-slash PATH entry and a backslash CLI directory are the same directory.
        var na = Normalize(a).Replace('/', '\\');
        var nb = Normalize(b).Replace('/', '\\');
        return na.Length > 0
            && nb.Length > 0
            && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }
}
