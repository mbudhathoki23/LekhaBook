using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    /// <summary>Only receipts with a synced parent and a readable file can leave the device.</summary>
    public async Task<(List<LocalAttachmentToUpload> Pending, HashSet<Guid> Known)> PendingReceiptsAsync(
        Guid companyId, Guid userId, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return ([], []);

        var ready = from file in db.LocalAttachmentFiles
                    join receipt in db.Attachments on file.AttachmentId equals receipt.Id
                    join entry in db.Transactions on receipt.TransactionId equals (Guid?)entry.Id
                    where receipt.CompanyId == companyId && !receipt.IsDeleted && file.UploadStatus == UploadStatus.Pending
                        && entry.CompanyId == companyId && entry.Version > 0
                    select new LocalAttachmentToUpload(receipt.Id, entry.Id, null, receipt.FileName, receipt.ContentType, file.LocalPath);
        var documents = from file in db.LocalAttachmentFiles
                        join receipt in db.Attachments on file.AttachmentId equals receipt.Id
                        join invoice in db.Invoices on receipt.InvoiceId equals (Guid?)invoice.Id
                        where receipt.CompanyId == companyId && !receipt.IsDeleted && file.UploadStatus == UploadStatus.Pending
                            && invoice.CompanyId == companyId && invoice.Version > 0
                        select new LocalAttachmentToUpload(receipt.Id, null, invoice.Id, receipt.FileName, receipt.ContentType, file.LocalPath);
        List<LocalAttachmentToUpload> pending = [.. await ready.ToListAsync(ct), .. await documents.ToListAsync(ct)];
        pending.RemoveAll(item => !_files.CanReadReceipt(db, companyId, item.LocalPath));
        if (pending.Count == 0) return ([], []);

        var entryIds = pending.Where(f => f.TransactionId != null).Select(f => f.TransactionId!.Value).Distinct().ToArray();
        var invoiceIds = pending.Where(f => f.InvoiceId != null).Select(f => f.InvoiceId!.Value).Distinct().ToArray();
        var known = await db.Attachments.Where(a => a.CompanyId == companyId
                && ((a.TransactionId != null && entryIds.Contains(a.TransactionId.Value))
                    || (a.InvoiceId != null && invoiceIds.Contains(a.InvoiceId.Value))))
            .Select(a => a.Id).ToHashSetAsync(ct);
        return (pending, known);
    }

    /// <summary>Confirm in place, or adopt the id of a matching file already on an older server.</summary>
    public async Task ConfirmReceiptAsync(Guid companyId, Guid userId, LocalAttachmentToUpload item,
        AttachmentDto server, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return;
        var local = await db.Attachments.FindAsync([item.AttachmentId], ct);
        if (local is null || local.CompanyId != companyId || local.TransactionId != server.TransactionId
            || local.TransactionId != item.TransactionId || local.InvoiceId != server.InvoiceId || local.InvoiceId != item.InvoiceId)
        {
            return;
        }

        var file = await db.LocalAttachmentFiles.FindAsync([local.Id], ct);
        if (local.Id != server.Id)
        {
            if (await db.Attachments.AnyAsync(a => a.Id == server.Id, ct)) return;

            if (file is not null) db.LocalAttachmentFiles.Remove(file);
            db.Attachments.Remove(local);
            local = new Attachment
            {
                Id = server.Id,
                CompanyId = companyId,
                TransactionId = server.TransactionId,
                InvoiceId = server.InvoiceId,
                FileName = server.FileName,
                ContentType = server.ContentType,
                SizeBytes = server.SizeBytes,
                CreatedBy = userId,
                CreatedAtUtc = server.CreatedAtUtc,
                UpdatedAtUtc = server.CreatedAtUtc,
                IsDeleted = local.IsDeleted,
            };
            db.Attachments.Add(local);
            if (file is not null && !local.IsDeleted)
            {
                file = new LocalAttachmentFile { AttachmentId = local.Id, LocalPath = file.LocalPath };
                db.LocalAttachmentFiles.Add(file);
            }
        }

        local.StorageKey = server.StorageKey;
        if (local.IsDeleted)
        {
            // Deleting a never-uploaded file normally needs no outbox row. This one reached the server.
            OutboxWriter.Add(db, local, SyncEntityType.Attachment, SyncOperation.Delete, new SyncDeletePayload(local.Id));
        }
        else if (file is not null)
        {
            file.UploadStatus = UploadStatus.Uploaded;
        }

        await db.SaveChangesAsync(ct);
    }
}
