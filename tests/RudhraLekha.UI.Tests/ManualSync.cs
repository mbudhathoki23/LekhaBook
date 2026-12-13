using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

internal sealed class ManualSync(SyncState result) : ISyncService, IConnectivityService
{
    public SyncState State { get; private set; } = SyncState.Synced;
    public int PendingCount => State == SyncState.Pending ? 2 : 0;
    public string? LastError => State == SyncState.Error ? "Server unavailable" : null;
    public bool IsOnline => State != SyncState.Offline;
    public event EventHandler? StateChanged;
    public event EventHandler? DataChanged;
    public void Pull() => DataChanged?.Invoke(this, EventArgs.Empty);

    public event EventHandler<bool>? OnlineChanged;

    public Task SyncNowAsync(CancellationToken cancellationToken = default)
    {
        State = result;
        StateChanged?.Invoke(this, EventArgs.Empty);
        if (!IsOnline) OnlineChanged?.Invoke(this, false);
        return Task.CompletedTask;
    }
}
