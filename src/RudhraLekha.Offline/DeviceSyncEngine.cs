using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RudhraLekha.Client;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>
/// Full offline-first sync engine for MAUI (phase 8):
/// - Debounced automatic push on local writes, connectivity restore, company switch, and 5-minute background ticks
/// - Pushes master data, transactions, adjustments, and deletes through /sync/push
/// - Uploads pending local attachments once their parent transactions have synced
/// - Pulls server changes cleanly into SQLite and raises DataChanged so open screens refresh
/// - Tracks conflicts/problems for user inspection &amp; resolution, and wipes company data on 403 revocation
/// </summary>
public sealed class DeviceSyncEngine : ISyncService, IDisposable
{
    private readonly IDbContextFactory<SqliteDbContext> _dbFactory;
    private readonly LocalBooksStore _localStore;
    private readonly ISessionService _session;
    private readonly IConnectivityService _connectivity;
    private readonly RudhraLekhaApi _api;
    private readonly CompanyApi _companyApi;
    private readonly ApiAttachmentService _remoteAttachments;
    private readonly ILogger<DeviceSyncEngine> _logger;

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly CancellationTokenSource _periodicSyncCts = new();
    private readonly ITimer _debounce;
    private int _queued;
    private volatile bool _disposed;
    private MeResponse? _lastProfile;
    private Guid? _lastSyncedCompanyId;

    /// <summary>Records this run uploaded: their echo in the download is not news to the screens.</summary>
    private readonly HashSet<(string Type, Guid Id)> _sent = [];

    private SyncState _state = SyncState.Synced;
    private int _pendingCount;
    private int _problemCount;
    private string? _lastError;
    private DateTime? _lastSyncedAtUtc;

    public event EventHandler? StateChanged;
    public event EventHandler? DataChanged;

    public DeviceSyncEngine(
        IDbContextFactory<SqliteDbContext> dbFactory,
        LocalBooksStore localStore,
        ISessionService session,
        IConnectivityService connectivity,
        RudhraLekhaApi api,
        CompanyApi companyApi,
        ApiAttachmentService remoteAttachments,
        ILogger<DeviceSyncEngine> logger)
    {
        _dbFactory = dbFactory;
        _localStore = localStore;
        _session = session;
        _lastProfile = session.Me;
        _connectivity = connectivity;
        _api = api;
        _companyApi = companyApi;
        _remoteAttachments = remoteAttachments;
        _logger = logger;

        _debounce = TimeProvider.System.CreateTimer(state => _ = SyncInternalAsync(CancellationToken.None),
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        connectivity.OnlineChanged += OnConnectivityChanged;
        session.Changed += OnSessionChanged;

        _ = RunPeriodicSyncAsync(_periodicSyncCts.Token);
    }

    public SyncState State => _session.IsLocalMode ? SyncState.LocalOnly : _state;
    public int PendingCount => _session.IsLocalMode ? 0 : _pendingCount;
    public int ProblemCount => _session.IsLocalMode ? 0 : _problemCount;
    public string? LastError => _lastError;
    public DateTime? LastSyncedAtUtc => _lastSyncedAtUtc;

    public async Task WaitUntilIdleAsync(CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        _syncLock.Release();
    }

    public void NotifyLocalWrite()
    {
        if (_disposed || _session.IsLocalMode || _session.CurrentCompany is null)
        {
            return;
        }

        _ = RefreshPendingCountAsync();

        if (!_connectivity.IsOnline)
        {
            UpdateState(SyncState.Offline);
            return;
        }

        // One reusable timer batches consecutive writes without racing a disposed cancellation source.
        _debounce.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    public Task SyncNowAsync(CancellationToken cancellationToken = default) =>
        SyncInternalAsync(cancellationToken);

    public async Task<IReadOnlyList<SyncIssueDto>> GetIssuesAsync(CancellationToken cancellationToken = default)
    {
        if (_session.IsLocalMode || _session.Me is not { } user || _session.CurrentCompany is not { } company) return [];

        var issues = await _localStore.GetSyncIssuesAsync(company.CompanyId, cancellationToken);
        if (_session.Me?.UserId != user.UserId || _session.CurrentCompany?.CompanyId != company.CompanyId) return [];
        return issues.Select(i => new SyncIssueDto(i.Id, i.EntityType, i.EntityId, i.Operation, i.Attempts, i.Error, i.CreatedAtUtc)).ToList();
    }

    public Task DiscardIssueAsync(long issueId, CancellationToken cancellationToken = default) =>
        ResolveIssueAsync(issueId, discard: true, cancellationToken);

    public Task RetryIssueAsync(long issueId, CancellationToken cancellationToken = default) =>
        ResolveIssueAsync(issueId, discard: false, cancellationToken);

    private async Task ResolveIssueAsync(long issueId, bool discard, CancellationToken ct)
    {
        if (_session.IsLocalMode || _session.Me is not { } user || _session.CurrentCompany is not { } company) return;

        await _localStore.ResolveSyncIssueAsync(user.UserId, company.CompanyId, issueId, discard, ct);
        await RefreshPendingCountAsync(ct);
        if (_connectivity.IsOnline)
        {
            await SyncInternalAsync(ct);
        }
    }

    private readonly record struct SyncTarget(Guid UserId, Guid CompanyId, string CompanyName);

    private bool HasSession(SyncTarget target) => !_disposed && _session.Me?.UserId == target.UserId;

    private async Task SyncInternalAsync(CancellationToken ct)
    {
        if (_disposed) return;
        // A company switch or a local edit during a push must trigger a follow-up. Coalesce all of
        // the requests that are already waiting, then take the selected company from the latest session.
        if (Interlocked.Exchange(ref _queued, 1) != 0)
        {
            await WaitUntilIdleAsync(ct);
            return;
        }

        try
        {
            await _syncLock.WaitAsync(ct);
        }
        finally
        {
            Volatile.Write(ref _queued, 0);
        }

        try
        {
            if (!_disposed) await SyncSelectedAsync(ct);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task SyncSelectedAsync(CancellationToken ct)
    {
        if (_session.IsLocalMode)
        {
            UpdateState(SyncState.LocalOnly);
            return;
        }

        if (!_session.IsSignedIn || _session.Me is not { } user)
        {
            return;
        }

        if (!_connectivity.IsOnline)
        {
            await RefreshPendingCountAsync(ct);
            UpdateState(SyncState.Offline);
            return;
        }

        try
        {
            UpdateState(SyncState.Syncing);
            await VerifyUnlistedCompaniesAsync(user, ct);
            if (_session.Me?.UserId != user.UserId || _session.CurrentCompany is not { } company)
            {
                UpdateState(SyncState.Synced);
                return;
            }

            _lastSyncedCompanyId = company.CompanyId;
            var target = new SyncTarget(user.UserId, company.CompanyId, company.Name);
            _logger.LogInformation("Starting sync for company {CompanyId}", target.CompanyId);

            _sent.Clear();
            await EnsureCompanyDetailsCachedAsync(target, ct);
            await PushAsync(target, ct);
            if (!HasSession(target)) return;
            await UploadPendingAttachmentsAsync(target, ct);
            var pulled = await PullAsync(target, ct);
            if (!HasSession(target)) return;
            await RefreshPendingCountAsync(ct);

            _lastError = null;
            _lastSyncedAtUtc = DateTime.UtcNow;

            if (_problemCount > 0)
            {
                UpdateState(SyncState.Error);
            }
            else if (_pendingCount > 0)
            {
                UpdateState(SyncState.Pending);
            }
            else
            {
                UpdateState(_connectivity.IsOnline ? SyncState.Synced : SyncState.Offline);
            }

            if (pulled > 0)
            {
                DataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sync failed");
            _lastError = ex.Message;
            UpdateState(_connectivity.IsOnline ? SyncState.Error : SyncState.Offline);
        }
    }

    private async Task EnsureCompanyDetailsCachedAsync(SyncTarget target, CancellationToken ct)
    {
        var companyId = target.CompanyId;
        var details = await _companyApi.GetCompanyAsync(companyId);
        if (!HasSession(target)) return;
        if (details.Ok && details.Value is not null)
        {
            await _localStore.EnsureCompanyMetadataAsync(details.Value, ct);

            // The plan may have lapsed or been renewed since the profile was loaded: it decides what can be entered.
            if (_session.CurrentCompany is { } current && current.CompanyId == companyId
                && current.ReadOnlyFromUtc != details.Value.ReadOnlyFromUtc)
            {
                await _session.RefreshAsync();
            }
        }
        else if (details.StatusCode == 403)
        {
            await RemoveRevokedCompanyAsync(target.UserId, companyId);
            throw new InvalidOperationException("Access to this company was revoked.");
        }
    }

    /// <summary>
    /// Sends the queue, one change per record at a time because the next is based on the version this one
    /// produces. Items are claimed before sending and their results recorded afterwards, both under the store's
    /// queue gate, so a change made meanwhile is queued behind rather than folded into what is already on its way.
    /// </summary>
    private async Task PushAsync(SyncTarget target, CancellationToken ct)
    {
        var companyId = target.CompanyId;
        var tried = new HashSet<long>();
        while (true)
        {
            if (!HasSession(target)) return;
            var batch = await _localStore.ClaimChangesAsync(companyId, tried, ct);
            if (!HasSession(target)) return;
            if (batch.Count == 0) return;

            tried.UnionWith(batch.Select(o => o.Id));
            _logger.LogInformation("Pushing {Count} outbox items", batch.Count);
            var request = new PushRequest(batch
                .Select(o => new PushItem(o.EntityType, o.Operation, o.PayloadJson, o.Id.ToString(), o.BaseVersion))
                .ToList());
            var result = await _api.SendAsync<PushResponse>(HttpMethod.Post, $"/api/companies/{companyId}/sync/push", request);

            if (!result.Ok)
            {
                if (result.StatusCode == 403)
                {
                    _logger.LogWarning("Received 403 on push - revoked, wiping company data");
                    await RemoveRevokedCompanyAsync(target.UserId, companyId);
                }
                else if (result.IsNetworkError)
                {
                    UpdateState(SyncState.Offline);
                }

                throw new InvalidOperationException($"Push failed: {result.Error} (status {result.StatusCode})");
            }

            if (result.Value is null)
            {
                throw new InvalidOperationException("Push returned null response");
            }

            if (_session.Me?.UserId != target.UserId) return;
            var accepted = await _localStore.RecordPushResultsAsync(companyId, batch, result.Value, ct);
            if (accepted.Count == 0) return;
            _sent.UnionWith(accepted);
            foreach (var (_, id) in accepted.Where(a => a.Type == SyncEntityType.Invoice))
            {
                _sent.UnionWith(InvoiceRules.EntryIds(id).Select(entry => (SyncEntityType.Transaction, entry)));
            }
        }
    }

    /// <summary>
    /// Sends photos taken or picked on this device, once their entry is on the server. Safe to repeat: a file
    /// the server already has (an earlier upload whose answer or local record was lost) is adopted, not sent again.
    /// </summary>
    private async Task UploadPendingAttachmentsAsync(SyncTarget target, CancellationToken ct)
    {
        var (pending, known) = await _localStore.PendingReceiptsAsync(target.CompanyId, target.UserId, ct);
        var uploader = new ReceiptUploader(target.CompanyId, _remoteAttachments, known);
        foreach (var item in pending)
        {
            if (!HasSession(target)) return;
            if (await uploader.UploadAsync(item, ct) is { } uploaded)
            {
                await _localStore.ConfirmReceiptAsync(target.CompanyId, target.UserId, item, uploaded, ct);
            }
        }
    }

    private async Task<int> PullAsync(SyncTarget target, CancellationToken ct)
    {
        var companyId = target.CompanyId;
        var start = await _localStore.LastPulledVersionAsync(companyId, ct);
        var since = start;
        const int take = SyncProtocol.DefaultPullSize;
        var pulledRows = new List<PulledRow>();
        long latestVersion = since;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!HasSession(target)) return 0;
            var response = await _api.GetAsync<PullResponse>(
                $"/api/companies/{companyId}/sync/pull?since={since}&take={take}&schema={SyncProtocol.Schema}");

            if (!response.Ok || response.Value is null)
            {
                if (response.StatusCode == 403)
                {
                    await RemoveRevokedCompanyAsync(target.UserId, companyId);
                }
                throw new InvalidOperationException($"Pull failed: {response.Error} (status {response.StatusCode})");
            }

            response.Value.ValidateDownload(since, take);
            pulledRows.AddRange(response.Value.Rows);
            latestVersion = response.Value.LatestVersion;

            if (response.Value.Rows.Count < take) break;
            since = response.Value.LatestVersion;
        }

        if (pulledRows.Count == 0 && start == latestVersion)
        {
            return 0;
        }

        var incoming = await _localStore.ApplyDownloadAsync(companyId, target.UserId, target.CompanyName, start,
            new PullResponse(latestVersion, pulledRows), ct);
        return incoming.Count(r => !_sent.Contains((r.EntityType, r.Id)));
    }

    private async Task RefreshPendingCountAsync(CancellationToken ct = default)
    {
        if (_session.IsLocalMode || _session.CurrentCompany is not { } company)
        {
            _pendingCount = 0;
            _problemCount = 0;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var outboxPending = await db.Outbox.CountAsync(o => o.CompanyId == company.CompanyId, ct);
            var attPending = await (
                from f in db.LocalAttachmentFiles
                join a in db.Attachments on f.AttachmentId equals a.Id
                where a.CompanyId == company.CompanyId && !a.IsDeleted && f.UploadStatus == UploadStatus.Pending
                select f.AttachmentId).CountAsync(ct);
            _pendingCount = outboxPending + attPending;
            _problemCount = await db.Outbox.CountAsync(o => o.CompanyId == company.CompanyId && o.LastError != null, ct);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (InvalidOperationException)
        {
            // No database open yet (signed out).
        }
    }

    private async Task VerifyUnlistedCompaniesAsync(MeResponse profile, CancellationToken ct)
    {
        // A profile refresh can remove the last selected company before it gets its next sync.
        // An incomplete profile alone is never grounds to delete unsent changes.
        if (_session.IsOffline) return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var cached = await db.Companies.AsNoTracking().Select(c => c.Id).ToListAsync(ct);
        foreach (var id in cached.Except(profile.Companies.Select(c => c.CompanyId)))
        {
            ct.ThrowIfCancellationRequested();
            if (_session.Me?.UserId != profile.UserId) return;
            var details = await _companyApi.GetCompanyAsync(id);
            if (details.StatusCode == 403)
            {
                await RemoveRevokedCompanyAsync(profile.UserId, id);
            }
        }
    }

    private async Task RemoveRevokedCompanyAsync(Guid userId, Guid companyId)
    {
        _logger.LogWarning("Removing revoked company {CompanyId} from the device", companyId);
        await DeviceRules.RevokeCompanyAsync(_localStore, _session, userId, companyId);
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateState(SyncState newState)
    {
        if (_state != newState)
        {
            _state = newState;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnConnectivityChanged(object? sender, bool online)
    {
        if (_session.IsLocalMode)
        {
            UpdateState(SyncState.LocalOnly);
            return;
        }

        if (online && _session.IsSignedIn)
        {
            _ = SyncInternalAsync(CancellationToken.None);
        }
        else
        {
            UpdateState(online ? SyncState.Synced : SyncState.Offline);
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        var previous = _lastProfile;
        _lastProfile = _session.Me;
        if (_session.IsLocalMode || _session.Me is not { } user)
        {
            _lastSyncedCompanyId = null;
            _pendingCount = _problemCount = 0;
            _lastError = null;
            _lastSyncedAtUtc = null;
            UpdateState(_session.IsLocalMode ? SyncState.LocalOnly : SyncState.Synced);
            return;
        }

        _ = RefreshPendingCountAsync();
        var selected = _session.CurrentCompany?.CompanyId;
        var changed = previous?.UserId != user.UserId || _lastSyncedCompanyId != selected
            || previous.Companies.Select(c => c.CompanyId).Except(user.Companies.Select(c => c.CompanyId)).Any();
        _lastSyncedCompanyId = selected;
        if (changed && _connectivity.IsOnline)
        {
            _ = SyncInternalAsync(CancellationToken.None);
        }
    }

    private async Task RunPeriodicSyncAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), ct);
                if (!_session.IsLocalMode && _connectivity.IsOnline && _session.IsSignedIn)
                {
                    await SyncInternalAsync(CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Periodic sync error");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connectivity.OnlineChanged -= OnConnectivityChanged;
        _session.Changed -= OnSessionChanged;
        _debounce.Dispose();
        _periodicSyncCts.Cancel();
        _periodicSyncCts.Dispose();
        // A push already waiting for its HTTP response still owns the semaphore and must release it.
        // The semaphore has no native wait handle and is collected with this engine.
    }
}
