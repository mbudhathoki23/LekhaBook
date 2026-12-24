using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    public async Task<long> LastPulledVersionAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SyncCheckpoints.Where(c => c.CompanyId == companyId).Select(c => c.LastPulledVersion)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>Save a complete download, its checkpoint and any file index changes in one transaction.</summary>
    public async Task<IReadOnlyList<PulledRow>> ApplyDownloadAsync(Guid companyId, Guid userId, string companyName,
        long start, PullResponse download, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return [];

        var checkpoint = await db.SyncCheckpoints.SingleOrDefaultAsync(s => s.CompanyId == companyId, ct);
        if ((checkpoint?.LastPulledVersion ?? 0) != start)
        {
            return []; // Discarding a conflict reset the cursor while the request was in flight.
        }

        download.ValidateDownload(start);

        // A pending or refused local change is still what the user last entered.
        var pending = await db.Outbox.Where(o => o.CompanyId == companyId)
            .Select(o => new { o.EntityType, o.EntityId }).ToListAsync(ct);
        var queued = pending.Select(o => (SyncEntityType.RowType(o.EntityType), o.EntityId)).ToHashSet();
        // The entries of a waiting document are part of that edit. Their ids follow from the document's.
        foreach (var (_, id) in queued.Where(q => q.Item1 == SyncEntityType.Invoice).ToList())
        {
            queued.UnionWith(InvoiceRules.EntryIds(id).Select(entry => (SyncEntityType.Transaction, entry)));
        }

        var incoming = download.Rows.Where(r => !queued.Contains((r.EntityType, r.Id))).ToList();

        if (!await db.Companies.AnyAsync(c => c.Id == companyId, ct))
        {
            var now = UtcNow;
            db.Companies.Add(new Company { Id = companyId, Name = companyName, CreatedAtUtc = now, UpdatedAtUtc = now });
        }

        await db.StageRowsAsync(companyId, incoming, ct);
        var removed = await RemoveDeletedFileIndexesAsync(db, ct);
        if (checkpoint is null)
        {
            db.SyncCheckpoints.Add(new SyncCheckpoint { CompanyId = companyId, LastPulledVersion = download.LatestVersion });
        }
        else
        {
            checkpoint.LastPulledVersion = download.LatestVersion;
        }

        await db.SaveChangesAsync(ct);
        foreach (var file in removed)
        {
            _files.DeleteReceipt(db, companyId, file.LocalPath);
        }

        return incoming;
    }

    private static async Task<List<LocalAttachmentFile>> RemoveDeletedFileIndexesAsync(SqliteDbContext db, CancellationToken ct)
    {
        var deleted = db.ChangeTracker.Entries<Attachment>().Where(e => e.Entity.IsDeleted)
            .Select(e => e.Entity.Id).ToArray();
        if (deleted.Length == 0) return [];

        var files = await db.LocalAttachmentFiles.Where(f => deleted.Contains(f.AttachmentId)).ToListAsync(ct);
        db.LocalAttachmentFiles.RemoveRange(files);
        return files;
    }
}
