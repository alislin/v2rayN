namespace v2rayN.LocalApi;

/// <summary>
/// Loopback TCP server (spec §1, §2, §9): random free port, per-start random token,
/// discovery file lifecycle, one connection = one request = one response.
/// </summary>
public sealed class LocalApiServer
{
    private const int ReadFrameTimeoutSeconds = 5;
    private const int AcceptLoopStopTimeoutSeconds = 2;
    private const string Tag = "LocalApi";

    private readonly LocalApiOptions _options;
    private readonly CommandDispatcher _dispatcher;
    private readonly LocalMutationGate _gate = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private string _token = string.Empty;
    private string _discoveryPath = string.Empty;

    public LocalApiServer(LocalApiOptions options)
    {
        _options = options;
        _dispatcher = new CommandDispatcher(options, _gate);
    }

    public int Port { get; private set; }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        _discoveryPath = Utils.GetConfigPath(LocalApiDiscovery.FileName);
        LocalApiDiscovery.Save(_discoveryPath, new LocalApiDiscoveryInfo
        {
            Port = Port,
            Token = _token,
            Pid = Environment.ProcessId,
            StartedUtc = DateTimeOffset.UtcNow
        });

        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));

        Logging.SaveLog($"{Tag} started on 127.0.0.1:{Port}");
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            _acceptTask?.Wait(TimeSpan.FromSeconds(AcceptLoopStopTimeoutSeconds));
        }
        catch
        {
            // Accept loop must not block shutdown.
        }

        if (!string.IsNullOrEmpty(_discoveryPath))
        {
            LocalApiDiscovery.Delete(_discoveryPath);
        }

        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _acceptTask = null;

        Logging.SaveLog($"{Tag} stopped");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var listener = _listener!;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                Logging.SaveLog(Tag, ex);
                continue;
            }

            // Fire and forget: one connection never blocks the accept loop.
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using var _ = client;
            client.NoDelay = true;
            await using var stream = client.GetStream();

            // Read frame with hard timeout, protects against silent/leaked connections (spec §9).
            byte[]? body;
            try
            {
                using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(ReadFrameTimeoutSeconds));
                body = await CliFrame.ReadFrameAsync(stream, readCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (CliFrameException)
            {
                return;
            }
            if (body is null)
            {
                return;
            }

            CliRequest request;
            try
            {
                request = CliFrame.ParseRequest(body);
            }
            catch (CliRequestException)
            {
                await WriteAndFlushAsync(stream, CliResponse.Fail(CliErrors.MalformedRequest, CliMsgs.MalformedRequest));
                return;
            }
            if (request is null)
            {
                return;
            }

            // Version gate (spec §1).
            if (request.V != CliCommands.Version)
            {
                await WriteAndFlushAsync(stream, CliResponse.Fail(CliErrors.VersionUnsupported, CliMsgs.VersionUnsupported));
                return;
            }

            // Constant-time token check; mismatch → 1001 and close (spec §1, §9).
            if (!TokenMatches(request.Token))
            {
                await WriteAndFlushAsync(stream, CliResponse.Fail(CliErrors.Unauthorized, CliMsgs.Unauthorized));
                return;
            }

            CliResponse response;
            try
            {
                response = await _dispatcher.DispatchAsync(request);
            }
            catch (Exception ex)
            {
                // Handler bug must not take the connection down silently (spec §4: 5000).
                Logging.SaveLog($"{Tag}.Dispatch {request.Cmd}", ex);
                response = CliResponse.Fail(
                    CliErrors.InternalError,
                    CliMsgs.InternalError,
                    CliProtocolJson.SerializeToElement(new { message = ex.Message }));
            }

            await WriteAndFlushAsync(stream, response);
        }
        catch (Exception ex)
        {
            // Socket I/O failures on a dying connection are routine; log and move on.
            Logging.SaveLog($"{Tag}.HandleClient", ex);
        }
    }

    private bool TokenMatches(string? provided)
    {
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(_token);
        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    private static async Task WriteAndFlushAsync(NetworkStream stream, CliResponse response)
    {
        await CliFrame.WriteFrameAsync(stream, response);
    }
}
