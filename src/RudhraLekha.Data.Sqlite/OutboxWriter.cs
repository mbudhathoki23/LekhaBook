using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

/// <summary>
/// Stages queue changes in the same context and transaction as the book change. Only the store commits.
/// Edits and removals run under the store's queue lock, shared with the sync engine.
/// </summary>
internal static class OutboxWriter
{
    public static void Add<T>(SqliteDbContext db, SyncEntity row, string entityType, string operation, T payload) =>
        db.Outbox.Add(new OutboxItem
        {
            CompanyId = row.CompanyId,
            EntityType = entityType,
            EntityId = row.Id,
            Operation = operation,
            PayloadJson = JsonSerializer.Serialize(payload, LocalBooksStore.SyncJson),
            BaseVersion = row.Version,
            CreatedAtUtc = row.UpdatedAtUtc,
        });

    /// <summary>Keep the queued id, timestamp and base version when replacing an unsent or refused edit.</summary>
    public static async Task EditAsync<TCreate, TUpdate>(
        SqliteDbContext db, SyncEntity row, string entityType, TCreate create, TUpdate update, CancellationToken ct)
    {
        var pending = await db.Outbox
            .Where(o => o.CompanyId == row.CompanyId && o.EntityType == entityType && o.EntityId == row.Id)
            .OrderByDescending(o => o.Id)
            .FirstOrDefaultAsync(ct);
        if (pending is { Operation: SyncOperation.Create or SyncOperation.Update } && CanRewrite(pending))
        {
            pending.PayloadJson = pending.Operation == SyncOperation.Create
                ? JsonSerializer.Serialize(create, LocalBooksStore.SyncJson)
                : JsonSerializer.Serialize(update, LocalBooksStore.SyncJson);
            pending.LastError = null;
            return;
        }

        Add(db, row, entityType, SyncOperation.Update, update);
    }

    /// <summary>An adjustment is queued separately on create but voided as a transaction.</summary>
    public static async Task RemoveAsync(SqliteDbContext db, SyncEntity row, string entityType, CancellationToken ct)
    {
        var isVoid = entityType is SyncEntityType.Transaction or SyncEntityType.Invoice;
        var pending = await db.Outbox
            .Where(o => o.CompanyId == row.CompanyId && o.EntityId == row.Id
                && (o.EntityType == entityType || (isVoid && o.EntityType == SyncEntityType.Adjustment)))
            .ToListAsync(ct);
        if (pending.All(CanRewrite))
        {
            db.Outbox.RemoveRange(pending);
            if (pending.Any(o => o.Operation == SyncOperation.Create))
            {
                return; // the server never received this record
            }
        }

        if (isVoid)
        {
            Add(db, row, entityType, SyncOperation.Void, new SyncVoidPayload(row.Id));
        }
        else
        {
            Add(db, row, entityType, SyncOperation.Delete, new SyncDeletePayload(row.Id));
        }
    }

    // An unanswered attempt may already be committed on the server. Queue the next change behind it.
    internal static bool CanRewrite(OutboxItem item) => item.Attempts == 0 || item.LastError is not null;
}
