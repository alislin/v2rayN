namespace v2rayN.CliProtocol;

/// <summary>
/// Pure spec for the local `v2rayn-cli auto schedule` commands (cli-fork-spec §4.5):
/// the scheduled-task name, the repeat-interval bounds and ISO-8601 duration parsing
/// for status output. BCL only and side-effect free; the actual Windows interaction
/// (Register-/Unregister-ScheduledTask via powershell.exe) lives in the CLI.
/// </summary>
public static class ScheduleSpec
{
    /// <summary>Scheduled task registering the periodic `auto run` invocation.</summary>
    public const string TaskName = "v2rayN-AutoRun";

    /// <summary>Arguments passed to the CLI exe inside the task action.</summary>
    public const string ActionArguments = "auto run";

    public const int DefaultIntervalMinutes = 30;
    public const int MinIntervalMinutes = 5;
    public const int MaxIntervalMinutes = 1440;

    /// <summary>Interval must fall within [MinIntervalMinutes, MaxIntervalMinutes].</summary>
    public static bool IsValidIntervalMinutes(int minutes)
    {
        return minutes >= MinIntervalMinutes && minutes <= MaxIntervalMinutes;
    }

    /// <summary>
    /// Parse the repetition interval exactly as Task Scheduler stores it ("PT30M", "PT1H",
    /// "PT1H30M", "P1D"…). Whole minutes only: a seconds component makes this return false
    /// so status can fall back to showing the raw string.
    /// </summary>
    public static bool TryParseIsoDurationMinutes(string? iso, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrEmpty(iso) || char.ToUpperInvariant(iso[0]) != 'P')
        {
            return false;
        }

        var i = 1;
        var inTime = false;
        var sawNumber = false;
        long totalMinutes = 0;
        long seconds = 0;
        while (i < iso.Length)
        {
            var c = char.ToUpperInvariant(iso[i]);
            if (c == 'T' && !inTime)
            {
                inTime = true;
                i++;
                continue;
            }
            if (!char.IsDigit(c))
            {
                return false;
            }

            var start = i;
            while (i < iso.Length && char.IsDigit(iso[i]))
            {
                i++;
            }
            if (i >= iso.Length || !int.TryParse(iso.AsSpan(start, i - start), out var value))
            {
                return false;
            }
            sawNumber = true;

            var unit = char.ToUpperInvariant(iso[i]);
            i++;
            if (unit == 'D' && !inTime)
            {
                totalMinutes += (long)value * 1440;
            }
            else if (unit == 'H' && inTime)
            {
                totalMinutes += (long)value * 60;
            }
            else if (unit == 'M' && inTime)
            {
                totalMinutes += value;
            }
            else if (unit == 'S' && inTime)
            {
                seconds += value;
            }
            else
            {
                return false;
            }

            // All contributions are positive, so once the total passes the int range no later
            // segment can bring it back — bail early. This also keeps the accumulator bounded
            // far from overflow on adversarial strings (the build enables checked arithmetic).
            if (totalMinutes > int.MaxValue)
            {
                return false;
            }
        }

        if (!sawNumber || seconds > 0 || totalMinutes > int.MaxValue)
        {
            return false;
        }
        minutes = (int)totalMinutes;
        return true;
    }
}
