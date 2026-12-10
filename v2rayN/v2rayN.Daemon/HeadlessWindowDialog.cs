namespace v2rayN.Daemon;

/// <summary>
/// Headless IWindowDialog adapter (cli-fork-spec §11): the daemon has no UI, every
/// dialog resolves to "cancelled". Mirrors v2rayN.WebAPI's adapter without referencing
/// its namespace (self-implemented, R1).
/// </summary>
public sealed class HeadlessWindowDialog : IWindowDialog
{
    public Task<bool> ShowDialogAsync<TViewModel>(TViewModel vm)
        where TViewModel : class => Task.FromResult(false);
}
