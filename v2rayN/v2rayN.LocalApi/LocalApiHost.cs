namespace v2rayN.LocalApi;

/// <summary>
/// Static facade the GUI hosts mount at startup and stop on exit (spec §6, §8).
/// Everything is guarded: Local API failures must never break GUI startup or exit.
/// </summary>
public static class LocalApiHost
{
    private static readonly object _gate = new();
    private static LocalApiServer? _server;

    /// <summary>Idempotent. Starts the loopback listener, writes the discovery file.</summary>
    public static void Start(LocalApiOptions? options = null)
    {
        LocalApiServer? server = null;
        try
        {
            lock (_gate)
            {
                if (_server is not null)
                {
                    return;
                }

                server = new LocalApiServer(options ?? new LocalApiOptions());
                server.Start();
                _server = server;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("LocalApiHost.Start", ex);
            try
            {
                // Stop() tolerates a not-yet-started/partially-started server: this releases
                // the already-bound listener when Start() failed midway (spec §8 wiring).
                server?.Stop();
            }
            catch
            {
                // Best effort cleanup.
            }
            _server = null;
        }
    }

    /// <summary>Idempotent. Cancels the accept loop, closes the listener, deletes the discovery file.</summary>
    public static void Stop()
    {
        try
        {
            lock (_gate)
            {
                _server?.Stop();
                _server = null;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("LocalApiHost.Stop", ex);
            _server = null;
        }
    }

    /// <summary>Port the server bound, or 0 when not running. Diagnostic use.</summary>
    public static int BoundPort
    {
        get
        {
            lock (_gate)
            {
                return _server?.Port ?? 0;
            }
        }
    }
}
