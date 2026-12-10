namespace v2rayN.Daemon;

/// <summary>
/// Boot-time second mutex (M4): an exclusive <c>guiConfigs/daemon.lock</c>
/// (<see cref="FileShare.None"/>, content = pid + start timestamp) acquired BEFORE any
/// ServiceLib call, so two daemons starting concurrently cannot both pass the
/// discovery-file check (TOCTOU). A crashed daemon leaves the file behind, but its handle
/// died with the process — the next start opens it exclusively and overwrites it, so only
/// a LIVE daemon can block startup. Released as the last step of the shutdown sequence.
/// Fork-owned file (cli-fork-spec §11), never touched by the GUI.
/// </summary>
public sealed class DaemonLock
{
    public const string FileName = "daemon.lock";

    private FileStream? _stream;

    public string LockPath { get; } = Path.Combine(AppContext.BaseDirectory, "guiConfigs", FileName);

    public bool TryAcquire()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
            // FileMode.Create overwrites a stale residue; while a live daemon holds the file
            // this open fails with a sharing violation.
            _stream = new FileStream(LockPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var payload = Encoding.UTF8.GetBytes($"pid={Environment.ProcessId};started={DateTimeOffset.UtcNow:O}\n");
            _stream.Write(payload, 0, payload.Length);
            _stream.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Release()
    {
        try
        {
            _stream?.Dispose();
            _stream = null;
            if (File.Exists(LockPath))
            {
                File.Delete(LockPath);
            }
        }
        catch
        {
            // Best effort: leftover residue carries no live lock and is overwritten next start.
        }
    }
}
