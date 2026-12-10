namespace v2rayN.CliProtocol;

/// <summary>Protocol version and the 9 command names (spec §1, §3).</summary>
public static class CliCommands
{
    public const int Version = 1;

    // Meta
    public const string Ping = "ping";
    public const string Status = "status";

    // R1 subscription
    public const string SubList = "sub.list";
    public const string SubUpdate = "sub.update";

    // R2 node
    public const string NodeList = "node.list";
    public const string NodeSelect = "node.select";

    // R3 routing
    public const string RouteList = "route.list";
    public const string RouteSet = "route.set";

    // R4 system proxy
    public const string SysProxySet = "sysproxy.set";

    // R5 probe (cli-fork-spec §4)
    public const string ProbeList = "probe.list";
    public const string ProbeAdd = "probe.add";
    public const string ProbeRemove = "probe.remove";
    public const string ProbeTest = "probe.test";

    // R6 auto switch (cli-fork-spec §4)
    public const string AutoShow = "auto.show";
    public const string AutoSet = "auto.set";
    public const string AutoRun = "auto.run";

    // R7 daemon (cli-fork-spec §11): graceful stop of the hosting daemon.
    public const string DaemonStop = "daemon.stop";
}

/// <summary>Error codes (spec §4).</summary>
public static class CliErrors
{
    public const int Ok = 0;
    public const int Unauthorized = 1001;
    public const int VersionUnsupported = 1002;
    public const int MalformedRequest = 1003;
    public const int Busy = 1004;
    public const int GuiNotReady = 2001;
    public const int UpdateInProgress = 2002;
    public const int UnknownCommand = 3000;
    public const int TargetNotFound = 3001;
    public const int TargetAmbiguous = 3002;
    public const int SubUpdateFailed = 3003;
    public const int SysProxyApplyTimeout = 3004;
    public const int InternalError = 5000;

    // R5/R6 probe / auto switch (cli-fork-spec §4.4)
    public const int AutoRunInProgress = 2003;
}

/// <summary>snake_case machine msg keys (spec §4).</summary>
public static class CliMsgs
{
    public const string Ok = "ok";
    public const string Unauthorized = "unauthorized";
    public const string VersionUnsupported = "version_unsupported";
    public const string MalformedRequest = "malformed_request";
    public const string Busy = "busy";
    public const string GuiNotReady = "gui_not_ready";
    public const string UpdateInProgress = "update_in_progress";
    public const string UnknownCommand = "unknown_command";
    public const string TargetNotFound = "target_not_found";
    public const string TargetAmbiguous = "target_ambiguous";
    public const string SubUpdateFailed = "sub_update_failed";
    public const string SysProxyApplyTimeout = "sysproxy_apply_timeout";
    public const string InternalError = "internal_error";

    // R7 daemon (cli-fork-spec §11): daemon.stop against a GUI host.
    public const string NotSupported = "not_supported";

    // R5/R6 probe / auto switch (cli-fork-spec §4.4)
    public const string AutoRunInProgress = "auto_run_in_progress";
}

/// <summary>
/// sysproxy.set string tokens and their ESysProxyType mapping (spec §3 R4):
/// clear→ForcedClear(0), auto→ForcedChange(1), unchanged→Unchanged(2), pac→Pac(3).
/// Numeric values kept as int so this library stays independent of ServiceLib.
/// </summary>
public static class SysProxyTokens
{
    public const string Clear = "clear";
    public const string Auto = "auto";
    public const string Unchanged = "unchanged";
    public const string Pac = "pac";

    public static bool TryGetTypeValue(string? token, out int typeValue)
    {
        switch (token)
        {
            case Clear:
                typeValue = 0;
                return true;
            case Auto:
                typeValue = 1;
                return true;
            case Unchanged:
                typeValue = 2;
                return true;
            case Pac:
                typeValue = 3;
                return true;
            default:
                typeValue = -1;
                return false;
        }
    }

    public static string TokenForTypeValue(int typeValue)
    {
        return typeValue switch
        {
            0 => Clear,
            1 => Auto,
            2 => Unchanged,
            3 => Pac,
            _ => Unchanged
        };
    }
}
