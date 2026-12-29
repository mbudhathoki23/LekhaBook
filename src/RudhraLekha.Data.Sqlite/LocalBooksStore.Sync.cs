using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    /// <summary>
    /// Claim at most one change per record. A refusal or an earlier attempt blocks everything behind it.
    /// Stream queue headers in order so unsent payloads beyond this batch never need to be loaded.
    /// A document waits while a new product on it was refused: the server would save it without the link that moves its
    /// stock, and nothing would say so (D70). In one batch the server sees to that itself.
    /// </summary>
    public async Task<List<OutboxItem>> ClaimChangesAsync(Guid companyId, IReadOnlySet<long> tried, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        using var held = await LockQueueAsync(ct);
        if (!IsCurrent(db)) return [];

        var headers = db.Outbox.Where(o => o.CompanyId == companyId).OrderBy(o => o.Id)
            .Select(o => new { o.Id, o.EntityType, o.EntityId, o.LastError });

        var waiting = await WaitingForProductsAsync(db, companyId, tried, ct);
        var seen = new HashSet<(string Type, Guid Id)>();
        var ids = new List<long>(SyncProtocol.MaxPushItems);
        await foreach (var change in headers.AsAsyncEnumerable().WithCancellation(ct))
        {
            var key = (SyncEntityType.RowType(change.EntityType), change.EntityId);
            if (!seen.Add(key) || tried.Contains(change.Id) || waiting.Contains(change.Id)
                || change.LastError?.StartsWith("Conflict", StringComparison.OrdinalIgnoreCase) == true)
            {
                continue;
            }

            ids.Add(change.Id);
            if (ids.Count == SyncProtocol.MaxPushItems) break;
        }

        if (ids.Count == 0) return [];

        var batch = await db.Outbox.Where(o => o.CompanyId == companyId && ids.Contains(o.Id))
            .OrderBy(o => o.Id).ToListAsync(ct);
        foreach (var item in batch)
        {
            item.ClaimedByUserId = db.OwnerId;
            item.Attempts++;
            item.LastError = null;
        }

        await db.SaveChangesAsync(ct);
        return batch;
    }

    /// <summary>The queued documents that name a new product which won't be sent with them, because it was refused.</summary>
    private static async Task<HashSet<long>> WaitingForProductsAsync(
        SqliteDbContext db, Guid companyId, IReadOnlySet<long> tried, CancellationToken ct)
    {
        var queue = db.Outbox.AsNoTracking().Where(o => o.CompanyId == companyId);
        var products = (await queue.Where(o => o.EntityType == SyncEntityType.Product && o.Operation == SyncOperation.Create)
            .Select(o => new { o.Id, o.EntityId, o.LastError }).ToListAsync(ct))
            .Where(o => tried.Contains(o.Id) || o.LastError?.StartsWith("Conflict", StringComparison.OrdinalIgnoreCase) == true)
            .Select(o => o.EntityId.ToString()).ToList();
        var waiting = new HashSet<long>();
        if (products.Count == 0) return waiting;

        await foreach (var document in queue.Where(o => o.EntityType == SyncEntityType.Invoice)
            .Select(o => new { o.Id, o.PayloadJson }).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (products.Exists(id => document.PayloadJson.Contains(id, StringComparison.OrdinalIgnoreCase))) waiting.Add(document.Id);
        }

        return waiting;
    }

    /// <summary>
    /// Match replies only to this batch. A change made during upload remains queued and inherits the
    /// accepted version. Record the version, final voucher number and queue removal in the same save.
    /// </summary>
    public async Task<IReadOnlyCollection<(string Type, Guid Id)>> RecordPushResultsAsync(
        Guid companyId, IReadOnlyList<OutboxItem> batch, PushResponse response, CancellationToken ct)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (batch.Count == 0 || batch.Any(o => o.CompanyId != companyId || o.ClaimedByUserId != db.OwnerId))
        {
            return [];
        }

        if (response.Results is null || response.Results.Any(r => r is null))
        {
            throw new InvalidDataException("The server returned an invalid list of sync results.");
        }

        var sent = batch.ToDictionary(o => o.Id);
        var ids = batch.Select(o => o.EntityId).Distinct().ToArray();
        var queued = await db.Outbox.Where(o => o.CompanyId == companyId && ids.Contains(o.EntityId))
            .OrderBy(o => o.Id).ToListAsync(ct);
        var byKey = queued.Where(o => sent.TryGetValue(o.Id, out var claim) && claim.RecordKey() == o.RecordKey()
                && claim.Operation == o.Operation && claim.PayloadJson == o.PayloadJson && claim.BaseVersion == o.BaseVersion)
            .ToDictionary(o => o.Id.ToString(), StringComparer.Ordinal);
        var byRecord = queued.ToLookup(o => o.RecordKey());
        var accepted = new Dictionary<(string Type, Guid Id), PushItemResult>();

        foreach (var result in response.Results)
        {
            if (result.IdempotencyKey is null || !byKey.Remove(result.IdempotencyKey, out var item)) continue;
            if (!result.Ok)
            {
                item.LastError = RefusalMessage(result.Error);
                continue;
            }

            if (result.Version is not > 0)
            {
                throw new InvalidDataException("The server accepted a change without a valid version.");
            }

            var key = item.RecordKey();
            accepted[key] = result;
            db.Outbox.Remove(item);
            if (byRecord[key].FirstOrDefault(o => o.Id > item.Id) is { } next)
            {
                next.BaseVersion = result.Version.Value;
            }
        }

        await ApplyVersionsAsync<Transaction>(db, companyId, SyncEntityType.Transaction, accepted, ct);
        await ApplyVersionsAsync<Account>(db, companyId, SyncEntityType.Account, accepted, ct);
        await ApplyVersionsAsync<PartyCategory>(db, companyId, SyncEntityType.PartyCategory, accepted, ct);
        await ApplyVersionsAsync<Product>(db, companyId, SyncEntityType.Product, accepted, ct);
        await ApplyVersionsAsync<Invoice>(db, companyId, SyncEntityType.Invoice, accepted, ct);
        await ApplyNumbersAsync(db, companyId, accepted, ct);
        await ApplyVersionsAsync<Attachment>(db, companyId, SyncEntityType.Attachment, accepted, ct);
        await db.SaveChangesAsync(ct);
        return accepted.Keys;
    }

    private static string RefusalMessage(string? error)
    {
        if (error is null) return "Rejected by server.";
        return error.Contains("Conflict", StringComparison.OrdinalIgnoreCase)
            && !error.StartsWith("Conflict", StringComparison.OrdinalIgnoreCase)
            ? $"Conflict: {error}"
            : error;
    }

    private static async Task ApplyVersionsAsync<T>(
        SqliteDbContext db, Guid companyId, string type,
        Dictionary<(string Type, Guid Id), PushItemResult> accepted, CancellationToken ct)
        where T : SyncEntity
    {
        var ids = accepted.Where(pair => pair.Key.Type == type)
            .Select(pair => pair.Key.Id).ToArray();
        if (ids.Length == 0) return;

        var rows = await db.Set<T>().Where(x => x.CompanyId == companyId && ids.Contains(x.Id)).ToListAsync(ct);
        foreach (var row in rows)
        {
            var result = accepted[(type, row.Id)];
            row.Version = result.Version!.Value;
            if (row is Transaction txn && !string.IsNullOrWhiteSpace(result.FinalVoucherNo))
            {
                txn.VoucherNo = result.FinalVoucherNo;
                txn.IsProvisionalNo = false;
            }

            if (row is Invoice invoice && !string.IsNullOrWhiteSpace(result.FinalVoucherNo))
            {
                invoice.Number = result.FinalVoucherNo;
            }
        }
    }

    /// <summary>The number the server gave a document goes on its entries too. The rest of those rows arrives with the next pull.</summary>
    private static async Task ApplyNumbersAsync(
        SqliteDbContext db, Guid companyId, Dictionary<(string Type, Guid Id), PushItemResult> accepted, CancellationToken ct)
    {
        var numbers = accepted.Where(a => a.Key.Type == SyncEntityType.Invoice && !string.IsNullOrWhiteSpace(a.Value.FinalVoucherNo))
            .ToDictionary(a => a.Key.Id, a => a.Value.FinalVoucherNo!);
        if (numbers.Count == 0) return;
        var ids = numbers.Keys.ToArray();
        foreach (var entry in await db.Transactions.Where(t => t.CompanyId == companyId && t.InvoiceId != null
            && ids.Contains(t.InvoiceId.Value)).ToListAsync(ct))
        {
            entry.VoucherNo = numbers[entry.InvoiceId!.Value];
            entry.IsProvisionalNo = false;
        }
    }

    /// <summary>Only the database that received the revocation can be cleared.</summary>
    public async Task RevokeCompanyAsync(Guid companyId, Guid userId, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return;

        var (paths, logoKey) = await db.DeleteCompanyCacheAsync(companyId, ct);
        _files.DeleteLogo(db, companyId, logoKey);
        foreach (var path in paths)
        {
            _files.DeleteReceipt(db, companyId, path);
        }
    }

    public async Task<List<LocalSyncIssue>> GetSyncIssuesAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Outbox.AsNoTracking()
            .Where(o => o.CompanyId == companyId && o.LastError != null)
            .OrderBy(o => o.Id)
            .Select(o => new LocalSyncIssue(o.Id, o.CompanyId, o.EntityType, o.EntityId, o.Operation, o.Attempts, o.LastError!, o.CreatedAtUtc))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Drops a refused change and goes back to what the server has. A record the server never accepted is removed
    /// from this device too, with anything queued that depends on it.
    /// </summary>
    public Task DiscardOutboxItemAsync(long outboxId, CancellationToken ct = default) =>
        ChangeOutboxItemAsync(outboxId, discard: true, issue: null, ct);

    public Task RetryOutboxItemAsync(long outboxId, CancellationToken ct = default) =>
        ChangeOutboxItemAsync(outboxId, discard: false, issue: null, ct);

    /// <summary>Actions from the issue list must still refer to a refusal for the selected user and company.</summary>
    public Task ResolveSyncIssueAsync(Guid userId, Guid companyId, long outboxId, bool discard, CancellationToken ct = default) =>
        ChangeOutboxItemAsync(outboxId, discard, (userId, companyId), ct);

    private async Task ChangeOutboxItemAsync(long outboxId, bool discard, (Guid User, Guid Company)? issue, CancellationToken ct)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.Outbox.FindAsync([outboxId], ct);
        if (item is null) return;
        if (issue is { } target && (item.LastError is null || item.CompanyId != target.Company
            || !db.IsOwnedBy(target.User))) return;

        if (!discard)
        {
            item.LastError = null;
            item.Attempts = 0;
            await db.SaveChangesAsync(ct);
            return;
        }

        var files = await OutboxDiscard.StageAsync(db, item, ct);

        // Download everything again, so the server copy replaces what this device showed.
        var checkpoint = await db.SyncCheckpoints.SingleOrDefaultAsync(s => s.CompanyId == item.CompanyId, ct);
        if (checkpoint is not null)
        {
            checkpoint.LastPulledVersion = 0;
        }

        await db.SaveChangesAsync(ct);
        foreach (var file in files)
        {
            _files.DeleteReceipt(db, item.CompanyId, file.LocalPath);
        }
    }
}
