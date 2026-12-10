namespace v2rayN.CliProtocol;

/// <summary>
/// Pure host-lifecycle decisions for the daemon (cli-fork-spec §11, 闭环 2/4):
/// single-host mutual exclusion over the discovery file, and the "only kill what we can
/// prove is ours" rule for orphan core cleanup. Pure functions so both the daemon and the
/// CLI test/copy them without touching ServiceLib.
/// </summary>
public static class DaemonProbes
{
    /// <summary>Core process names a v2rayN host may have left running (bin directory layout).</summary>
    public static readonly string[] KnownCoreProcessNames = ["xray", "xray.exe", "sing-box", "sing-box.exe"];

    /// <summary>Process names a v2rayN host (GUI or daemon) may present while owning the discovery file.</summary>
    public static readonly string[] KnownHostProcessNames = ["v2rayN", "v2rayN.Daemon"];

    /// <summary>
    /// PID liveness with a process-name guard (M1): protects against PID reuse between the
    /// discovery-file snapshot and the action taken on it. Only a process whose name matches
    /// a known v2rayN host counts as the host; anything else is treated as "host is gone".
    /// </summary>
    public static bool IsKnownHostProcess(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }
        try
        {
            using var process = Process.GetProcessById(pid);
            return KnownHostProcessNames.Any(name =>
                string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Mutual exclusion: a live discovery file (present + owning PID alive) means another
    /// host — GUI or daemon — already owns this guiConfigs tree; a second host must exit.
    /// A stale file (dead PID) does NOT block startup.
    /// </summary>
    public static bool LiveHostPresent(bool discoveryFileExists, bool pidAlive) => discoveryFileExists && pidAlive;

    /// <summary>
    /// Orphan core rule (闭环 4): a leftover core process may only be killed when its image
    /// path sits inside the host bin directory. Anything outside is not provably ours and
    /// must be left alone.
    /// </summary>
    public static bool ShouldKillOrphanCore(string? processName, string? processImagePath, string? binRoot)
    {
        if (string.IsNullOrWhiteSpace(processName)
            || string.IsNullOrWhiteSpace(processImagePath)
            || string.IsNullOrWhiteSpace(binRoot))
        {
            return false;
        }

        var known = KnownCoreProcessNames.Any(name =>
            string.Equals(processName, name, StringComparison.OrdinalIgnoreCase));
        if (!known)
        {
            return false;
        }

        var binFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(binRoot)) + Path.DirectorySeparatorChar;
        var imageFull = Path.GetFullPath(processImagePath);
        return imageFull.StartsWith(binFull, StringComparison.OrdinalIgnoreCase);
    }
}
