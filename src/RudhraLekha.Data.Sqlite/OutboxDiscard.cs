using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;

namespace RudhraLekha.Data.Sqlite;

/// <summary>Stage the discarded change and its dependants in a single SaveChanges. Only remove files after commit.</summary>
internal static class OutboxDiscard
{
    public static async Task<List<LocalAttachmentFile>> StageAsync(SqliteDbContext db, OutboxItem item, CancellationToken ct)
    {
        var key = item.RecordKey();
        var changes = await db.Outbox
            .Where(o => o.CompanyId == item.CompanyId && o.EntityId == item.EntityId && o.Id >= item.Id)
            .ToListAsync(ct);
        db.Outbox.RemoveRange(changes.Where(o => o.RecordKey() == key));

        // For an update or delete, the next full pull will restore the server's copy.
        if (item.Operation != SyncOperation.Create)
        {
            return [];
        }

        if (key.Type == SyncEntityType.PartyCategory)
        {
            await RemovePartyCategoryAsync(db, item.CompanyId, item.EntityId, ct);
            return [];
        }

        if (key.Type is not (SyncEntityType.Account or SyncEntityType.Transaction))
        {
            return [];
        }

        var companyId = item.CompanyId;
        Guid? accountId = key.Type == SyncEntityType.Account ? item.EntityId : null;
        if (accountId.HasValue)
        {
            db.Accounts.RemoveRange(await db.Accounts
                .Where(a => a.CompanyId == companyId && a.Id == accountId).ToListAsync(ct));
        }

        var entries = db.Transactions.Where(t => t.CompanyId == companyId);
        entries = accountId.HasValue
            ? entries.Where(t => t.FromAccountId == accountId || t.ToAccountId == accountId)
            : entries.Where(t => t.Id == item.EntityId);
        var entryIds = entries.Select(t => t.Id);
        if (accountId.HasValue)
        {
            db.Outbox.RemoveRange(await db.Outbox.Where(o => o.CompanyId == companyId
                && (o.EntityType == SyncEntityType.Transaction || o.EntityType == SyncEntityType.Adjustment)
                && entryIds.Contains(o.EntityId)).ToListAsync(ct));
        }

        var receipts = db.Attachments.Where(a => a.CompanyId == companyId
            && ((accountId != null && a.AccountId == accountId)
                || (a.TransactionId != null && entryIds.Contains(a.TransactionId.Value))));
        var receiptIds = receipts.Select(a => a.Id);
        var files = await db.LocalAttachmentFiles.Where(f => receiptIds.Contains(f.AttachmentId)).ToListAsync(ct);
        db.LocalAttachmentFiles.RemoveRange(files);
        db.Outbox.RemoveRange(await db.Outbox.Where(o => o.CompanyId == companyId
            && o.EntityType == SyncEntityType.Attachment && receiptIds.Contains(o.EntityId)).ToListAsync(ct));
        db.Attachments.RemoveRange(await receipts.ToListAsync(ct));
        db.Transactions.RemoveRange(await entries.ToListAsync(ct));
        return files;
    }

    private static async Task RemovePartyCategoryAsync(SqliteDbContext db, Guid companyId, Guid categoryId, CancellationToken ct)
    {
        var parties = db.Accounts.Where(a => a.CompanyId == companyId && a.PartyCategoryId == categoryId);
        var partyIds = parties.Select(a => a.Id);
        var pending = await db.Outbox.Where(o => o.CompanyId == companyId && o.EntityType == SyncEntityType.Party
            && partyIds.Contains(o.EntityId)).ToListAsync(ct);

        // The upload must match the local party, but never change a request whose reply may have been lost.
        foreach (var change in pending.Where(OutboxWriter.CanRewrite))
        {
            ClearCategory(change, categoryId);
        }

        foreach (var party in await parties.ToListAsync(ct))
        {
            party.PartyCategoryId = null;
        }

        db.PartyCategories.RemoveRange(await db.PartyCategories
            .Where(c => c.CompanyId == companyId && c.Id == categoryId).ToListAsync(ct));
    }

    private static void ClearCategory(OutboxItem change, Guid categoryId)
    {
        var json = LocalBooksStore.SyncJson;
        if (change.Operation == SyncOperation.Create
            && JsonSerializer.Deserialize<SavePartyRequest>(change.PayloadJson, json) is { } party
            && party.CategoryId == categoryId)
        {
            change.PayloadJson = JsonSerializer.Serialize(party with { CategoryId = null }, json);
        }
        else if (change.Operation == SyncOperation.Update
            && JsonSerializer.Deserialize<SyncPartyUpdatePayload>(change.PayloadJson, json) is { Party: { } edit } payload
            && edit.CategoryId == categoryId)
        {
            change.PayloadJson = JsonSerializer.Serialize(payload with { Party = edit with { CategoryId = null } }, json);
        }
    }
}
