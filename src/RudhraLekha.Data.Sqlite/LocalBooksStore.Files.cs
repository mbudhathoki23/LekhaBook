using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    public async Task<LocalResult<AttachmentFile>> GetLocalLogoAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var company = await db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted, ct);
        if (company?.LogoStorageKey is not { } key || company.LogoContentType is not { } contentType)
        {
            return LocalResult<AttachmentFile>.NotFound();
        }

        var path = _files.LogoPath(db, companyId, key);
        if (path is null || !File.Exists(path))
        {
            return LocalResult<AttachmentFile>.NotFound();
        }

        return LocalResult<AttachmentFile>.Success(new AttachmentFile(key, contentType, await File.ReadAllBytesAsync(path, ct)));
    }

    public async Task<LocalResult<bool>> SaveLocalLogoAsync(Guid companyId, byte[] bytes, string contentType, CancellationToken ct = default)
    {
        if (!UploadRules.IsLogoType(contentType))
        {
            return LocalResult<bool>.BadRequest("Logo must be a JPEG, PNG or WebP image.");
        }

        if (bytes.Length == 0 || bytes.Length > UploadRules.MaxLogoBytes)
        {
            return LocalResult<bool>.BadRequest("Logo too large. Maximum 2 MB.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        using var held = await LockQueueAsync(ct);
        if (!IsCurrent(db)) return LocalResult<bool>.UserChanged();

        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted, ct);
        if (company is null)
        {
            return LocalResult<bool>.NotFound();
        }

        var path = _files.NewLogoPath(db, companyId, contentType);
        var oldKey = company.LogoStorageKey;
        company.LogoStorageKey = Path.GetFileName(path);
        company.LogoContentType = contentType.ToLowerInvariant();
        company.UpdatedAtUtc = UtcNow;
        await DeviceFiles.SaveAsync(db, path, bytes, ct);
        _files.DeleteLogo(db, companyId, oldKey);
        return LocalResult<bool>.Success(true, 204);
    }

    public async Task<LocalResult<bool>> DeleteLocalLogoAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        using var held = await LockQueueAsync(ct);
        if (!IsCurrent(db)) return LocalResult<bool>.UserChanged();

        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted, ct);
        if (company is null)
        {
            return LocalResult<bool>.NotFound();
        }

        if (company.LogoStorageKey is not { } oldKey) return LocalResult<bool>.Success(true, 204);
        company.LogoStorageKey = null;
        company.LogoContentType = null;
        company.UpdatedAtUtc = UtcNow;
        await db.SaveChangesAsync(ct);
        _files.DeleteLogo(db, companyId, oldKey);
        return LocalResult<bool>.Success(true, 204);
    }

    // ---------------- Attachments (Offline-first file storage + upload queue) ----------------

    public async Task<LocalResult<AttachmentDto>> SaveLocalAttachmentAsync(
        Guid companyId, Guid? transactionId, string fileName, string contentType, byte[] bytes, Guid userId, bool pendingUpload,
        Guid? invoiceId = null, CancellationToken ct = default)
    {
        if (ReceiptContent.Validate(fileName, contentType, bytes.LongLength) is { } error)
        {
            return LocalResult<AttachmentDto>.BadRequest(error);
        }

        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<AttachmentDto>.UserChanged();

        // One live parent: an entry, or a document (whose own entries never hold files).
        var found = (transactionId, invoiceId) switch
        {
            ({ } entry, null) => await db.Transactions.AnyAsync(t => t.Id == entry && t.CompanyId == companyId && !t.IsDeleted
                && t.Status == TransactionStatus.Posted && t.InvoiceId == null, ct),
            (null, { } document) => await db.Invoices.AnyAsync(i => i.Id == document && i.CompanyId == companyId && !i.IsDeleted
                && i.Status == TransactionStatus.Posted, ct),
            _ => false,
        };
        if (!found)
        {
            return LocalResult<AttachmentDto>.BadRequest("Transaction not found.");
        }

        var count = await db.Attachments.CountAsync(a => a.CompanyId == companyId && a.TransactionId == transactionId && a.InvoiceId == invoiceId && !a.IsDeleted, ct);
        if (count >= UploadRules.MaxAttachmentsPerEntry)
        {
            return LocalResult<AttachmentDto>.BadRequest($"An entry can have at most {UploadRules.MaxAttachmentsPerEntry} attachments.");
        }

        var id = Guid.CreateVersion7();
        var localPath = _files.NewReceiptPath(db, companyId, contentType);
        var now = UtcNow;
        var attachment = new Attachment
        {
            Id = id,
            CompanyId = companyId,
            TransactionId = transactionId,
            InvoiceId = invoiceId,
            FileName = fileName,
            ContentType = contentType.ToLowerInvariant(),
            SizeBytes = bytes.Length,
            StorageKey = null,
        };
        StampCreated(attachment, now, userId);

        db.Attachments.Add(attachment);
        db.LocalAttachmentFiles.Add(new LocalAttachmentFile
        {
            AttachmentId = id,
            LocalPath = localPath,
            UploadStatus = pendingUpload ? UploadStatus.Pending : UploadStatus.Uploaded,
        });
        await DeviceFiles.SaveAsync(db, localPath, bytes, ct);

        return LocalResult<AttachmentDto>.Success(BookDtos.Attachment(attachment), 201);
    }

    /// <summary>The entry or the document a file hangs on, or null when the file isn't here.</summary>
    public async Task<(Guid? TransactionId, Guid? InvoiceId)?> AttachmentParentAsync(Guid companyId, Guid attachmentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var parent = await db.Attachments.AsNoTracking().Where(a => a.CompanyId == companyId && a.Id == attachmentId && !a.IsDeleted)
            .Select(a => new { a.TransactionId, a.InvoiceId }).SingleOrDefaultAsync(ct);
        return parent is null ? null : (parent.TransactionId, parent.InvoiceId);
    }

    public Task<LocalResult<List<AttachmentDto>>> GetAttachmentsAsync(Guid companyId, Guid? transactionId, CancellationToken ct = default) =>
        GetVisibleAttachmentsAsync(companyId, transactionId, null, ct);

    public async Task<LocalResult<List<AttachmentDto>>> GetVisibleAttachmentsAsync(
        Guid companyId, Guid? transactionId, IReadOnlySet<TransactionType>? visible, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.Attachments.AsNoTracking().Where(a => a.CompanyId == companyId && !a.IsDeleted);
        if (visible is not null)
        {
            var allowed = visible.ToArray();
            var entries = db.Transactions.Where(t => t.CompanyId == companyId && !t.IsDeleted && allowed.Contains(t.Type));
            query = query.Where(a => entries.Any(t => t.Id == a.TransactionId));
        }

        if (transactionId is { } tid)
        {
            query = query.Where(a => a.TransactionId == tid);
        }

        var list = await query.OrderByDescending(a => a.CreatedAtUtc).ToListAsync(ct);
        return LocalResult<List<AttachmentDto>>.Success(list.Select(BookDtos.Attachment).ToList());
    }

    /// <summary>The caller has checked that the user may see this document.</summary>
    public async Task<LocalResult<List<AttachmentDto>>> GetInvoiceAttachmentsAsync(Guid companyId, Guid invoiceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var list = await db.Attachments.AsNoTracking()
            .Where(a => a.CompanyId == companyId && a.InvoiceId == invoiceId && !a.IsDeleted)
            .OrderByDescending(a => a.CreatedAtUtc).ToListAsync(ct);
        return LocalResult<List<AttachmentDto>>.Success(list.Select(BookDtos.Attachment).ToList());
    }

    public async Task<AttachmentFile?> TryReadLocalAttachmentFileAsync(Guid companyId, Guid attachmentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var att = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attachmentId && a.CompanyId == companyId && !a.IsDeleted, ct);
        if (att is null)
        {
            return null;
        }

        var local = await db.LocalAttachmentFiles.AsNoTracking().SingleOrDefaultAsync(f => f.AttachmentId == attachmentId, ct);
        if (local is null || !_files.CanReadReceipt(db, companyId, local.LocalPath))
        {
            return null;
        }

        return new AttachmentFile(att.FileName, att.ContentType, await File.ReadAllBytesAsync(local.LocalPath, ct));
    }

    public async Task CacheDownloadedAttachmentAsync(Guid companyId, Guid attachmentId, string fileName, byte[] bytes, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        using var held = await LockQueueAsync(ct);
        if (!IsCurrent(db)) return;

        var receipt = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(
            a => a.CompanyId == companyId && a.Id == attachmentId && !a.IsDeleted, ct);
        if (receipt is null || bytes.LongLength != receipt.SizeBytes || !UploadRules.IsAttachmentType(receipt.ContentType))
        {
            return; // Discarded, revoked or incomplete while downloading.
        }

        var existing = await db.LocalAttachmentFiles.FindAsync([attachmentId], ct);
        if (existing is { UploadStatus: not UploadStatus.Uploaded })
        {
            return; // Never replace pending user work with a download.
        }

        var oldPath = existing?.LocalPath;
        var path = _files.NewReceiptPath(db, companyId, receipt.ContentType);
        if (existing is null)
        {
            db.LocalAttachmentFiles.Add(new LocalAttachmentFile
            {
                AttachmentId = attachmentId,
                LocalPath = path,
                UploadStatus = UploadStatus.Uploaded,
            });
        }
        else
        {
            existing.LocalPath = path;
        }

        await DeviceFiles.SaveAsync(db, path, bytes, ct);
        if (oldPath is not null) _files.DeleteReceipt(db, companyId, oldPath);
    }

    public async Task<LocalResult<bool>> DeleteAttachmentAsync(Guid companyId, Guid attachmentId, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<bool>.UserChanged();

        var att = await db.Attachments.SingleOrDefaultAsync(a => a.Id == attachmentId && a.CompanyId == companyId && !a.IsDeleted, ct);
        if (att is null)
        {
            return LocalResult<bool>.NotFound();
        }

        var wasSynced = att.Version > 0 || att.StorageKey is not null;
        var now = UtcNow;
        att.IsDeleted = true;
        att.UpdatedAtUtc = now;
        att.UpdatedBy = userId;

        var local = await db.LocalAttachmentFiles.FindAsync([attachmentId], ct);
        if (local is not null && !wasSynced)
        {
            db.LocalAttachmentFiles.Remove(local);
        }

        if (enqueueOutbox && wasSynced)
        {
            OutboxWriter.Add(db, att, SyncEntityType.Attachment, SyncOperation.Delete,
                new SyncDeletePayload(attachmentId));
        }

        await db.SaveChangesAsync(ct);
        if (local is not null && !wasSynced)
        {
            _files.DeleteReceipt(db, companyId, local.LocalPath);
        }

        return LocalResult<bool>.Success(true, 204);
    }
}
