namespace v2rayN.LocalApi;

/// <summary>
/// daemon.stop (cli-fork-spec §11): asks the hosting daemon for a graceful shutdown.
/// A daemon host registers LocalApiOptions.ShutdownRequested; a GUI host leaves it null
/// and this command answers 5000/not_supported (CLI maps that to exit code 1).
/// Ordering guarantee: the callback only *schedules* the shutdown (signal / delayed exit),
/// so the response frame is flushed to the client before the process actually exits.
/// </summary>
public static class DaemonHandlers
{
    public static async Task<CliResponse> DaemonStopAsync(LocalApiOptions options)
    {
        var callback = options.ShutdownRequested;
        if (callback is null)
        {
            return CliResponse.Fail(CliErrors.InternalError, CliMsgs.NotSupported);
        }

        try
        {
            await callback();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("LocalApi.DaemonStop", ex);
            return CliResponse.Fail(CliErrors.InternalError, CliMsgs.InternalError);
        }

        return CliResponse.Success(CliProtocolJson.SerializeToElement(new DaemonStopData { Accepted = true }));
    }
}
