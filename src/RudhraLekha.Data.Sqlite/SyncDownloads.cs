using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

/// <summary>Stage a download on the caller's context. The caller saves rows and checkpoint together.</summary>
public static class SyncDownloads
{
    /// <summary>Never commit a cursor that could skip an unreadable change or repeat the same full page.</summary>
    public static void ValidateDownload(this PullResponse download, long start, int? pageSize = null)
    {
        if (download.LatestVersion < start || download.Rows is null || download.Rows.Count > pageSize)
        {
            throw new InvalidDataException("The server returned an invalid sync position or page size.");
        }

        var previous = start;
        foreach (var row in download.Rows)
        {
            if (row is null || row.Version <= previous || row.Version > download.LatestVersion
                || row.Id == Guid.Empty || string.IsNullOrWhiteSpace(row.Payload)
                || row.EntityType is not (SyncEntityType.PartyCategory or SyncEntityType.Account
                    or SyncEntityType.Transaction or SyncEntityType.Attachment or SyncEntityType.Product or SyncEntityType.Invoice))
            {
                throw new InvalidDataException("The server returned an unsupported or out-of-order change.");
            }

            previous = row.Version;
        }

        if (download.Rows.Count == pageSize && download.LatestVersion != previous)
        {
            throw new InvalidDataException("A full sync page must end at its last record.");
        }
    }

    public static async Task StageRowsAsync(
        this SqliteDbContext db, Guid companyId, IReadOnlyList<PulledRow> incoming, CancellationToken ct = default)
    {
        var rows = incoming.ToLookup(r => r.EntityType);
        await StageAsync<PartyCategory>(db, companyId, rows[SyncEntityType.PartyCategory], ct);
        await StageAsync<Account>(db, companyId, rows[SyncEntityType.Account], ct);
        await StageAsync<Product>(db, companyId, rows[SyncEntityType.Product], ct);
        await StageAsync<Invoice>(db, companyId, rows[SyncEntityType.Invoice], ct);
        await StageAsync<Transaction>(db, companyId, rows[SyncEntityType.Transaction], ct);
        await StageAsync<Attachment>(db, companyId, rows[SyncEntityType.Attachment], ct);
        await RemoveUnpostedEntriesAsync(db, companyId, ct);
    }

    /// <summary>
    /// A device works out a document's entries with the settings it knows. When the server posted fewer, for example
    /// because VAT became part of the cost, the extra one exists only here and would keep changing a balance.
    /// </summary>
    private static async Task RemoveUnpostedEntriesAsync(SqliteDbContext db, Guid companyId, CancellationToken ct)
    {
        foreach (var invoice in db.ChangeTracker.Entries<Invoice>().Select(e => e.Entity).ToList())
        {
            var posted = invoice.IsLive
                ? InvoiceRules.PostingsOf(invoice).Select(p => InvoiceRules.EntryId(invoice.Id, p.Type)).ToArray() : [];
            db.Transactions.RemoveRange(await db.Transactions.Where(t => t.CompanyId == companyId && t.InvoiceId == invoice.Id
                && t.Version == 0 && !posted.Contains(t.Id)).ToListAsync(ct));
        }
    }

    private static async Task StageAsync<T>(
        SqliteDbContext db, Guid companyId, IEnumerable<PulledRow> rows, CancellationToken ct)
        where T : SyncEntity
    {
        // A record may change again as the server sends later pages. Only its last version needs writing.
        var latest = rows.GroupBy(r => r.Id).Select(g => g.MaxBy(r => r.Version)!);
        foreach (var page in latest.Chunk(SyncProtocol.DefaultPullSize))
        {
            var ids = page.Select(r => r.Id).ToArray();
            var existing = await db.Set<T>()
                .Where(x => x.CompanyId == companyId && ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, ct);

            foreach (var row in page)
            {
                var entity = JsonSerializer.Deserialize<T>(row.Payload, LocalBooksStore.SyncJson);
                if (entity is null || entity.Id != row.Id || entity.CompanyId != companyId)
                {
                    throw new InvalidDataException("The downloaded record does not match the requested company and row.");
                }

                entity.Version = row.Version;
                entity.UpdatedAtUtc = row.UpdatedAtUtc;
                entity.UpdatedBy = row.UpdatedBy;
                entity.UpdatedOnDevice = row.UpdatedOnDevice;
                entity.IsDeleted = row.IsDeleted;

                if (!existing.TryGetValue(row.Id, out var current))
                {
                    db.Add(entity);
                    continue;
                }

                // The user deleted a pending receipt, but its POST committed and the reply was lost.
                // The first server echo is our confirmation. Carry the delete forward to the next push.
                if (current is Attachment { Version: 0, IsDeleted: true, StorageKey: null } local
                    && entity is Attachment { IsDeleted: false } server
                    && local.CreatedBy == server.CreatedBy && local.TransactionId == server.TransactionId
                    && local.InvoiceId == server.InvoiceId)
                {
                    local.StorageKey = server.StorageKey;
                    local.Version = server.Version;
                    OutboxWriter.Add(db, local, SyncEntityType.Attachment, SyncOperation.Delete, new SyncDeletePayload(local.Id));
                    continue;
                }

                db.Entry(current).CurrentValues.SetValues(entity);
                if (current is Invoice document && entity is Invoice sent) db.ReplaceLines(document, sent.Lines);
            }
        }
    }
}
