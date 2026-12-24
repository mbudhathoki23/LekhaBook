using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

internal sealed partial class BooksWriter
{
    public Task<WriteResult> CreateAttachmentAsync(Attachment attachment, bool canReplay) => WriteAsync(async () =>
    {
        if (await CheckParentAsync(attachment, forDelete: false) is { } refused)
        {
            return refused;
        }

        var (transactionId, invoiceId) = (attachment.TransactionId, attachment.InvoiceId);

        // Resolve a simultaneous retry before checking the limit, even when the original took the last slot.
        if (canReplay && await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attachment.Id) is { } saved)
        {
            return saved.CompanyId == companyId && saved.TransactionId == transactionId && saved.InvoiceId == invoiceId && saved.CreatedBy == member.UserId && !saved.IsDeleted
                ? new WriteResult(WriteStatus.Replayed, saved)
                : WriteResult.Conflict("That id is already in use.");
        }

        var count = await db.Attachments.CountAsync(a => a.CompanyId == companyId && a.TransactionId == transactionId && a.InvoiceId == invoiceId && !a.IsDeleted);
        if (count >= UploadRules.MaxAttachmentsPerEntry)
        {
            return WriteResult.Invalid("file", $"An entry can have at most {UploadRules.MaxAttachmentsPerEntry} attachments.");
        }

        db.Attachments.Add(attachment);
        return new WriteResult(WriteStatus.Created, attachment);
    });

    public Task<WriteResult> DeleteAttachmentAsync(Guid attachmentId, bool replayDeleted) => WriteAsync(async () =>
    {
        var attachment = await db.Attachments.SingleOrDefaultAsync(a => a.Id == attachmentId && a.CompanyId == companyId);
        if (attachment is null || (attachment.IsDeleted && !replayDeleted))
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That attachment doesn't exist.");
        }

        if (attachment.IsDeleted)
        {
            return new WriteResult(WriteStatus.Replayed, attachment);
        }

        if (await CheckParentAsync(attachment, forDelete: true) is { } refused)
        {
            return refused;
        }

        attachment.IsDeleted = true;
        return new WriteResult(WriteStatus.Saved, attachment);
    });

    /// <summary>
    /// A file hangs on exactly one live entry or document, and changing it needs the right to edit that. Files of a
    /// document's entries belong to the document.
    /// </summary>
    private async Task<WriteResult?> CheckParentAsync(Attachment attachment, bool forDelete)
    {
        var (zone, today) = await TodayAsync();
        string? denied;
        if (attachment is { TransactionId: { } entryId, InvoiceId: null }
            && await FindTransactionAsync(entryId) is { InvoiceId: null } entry && (forDelete || entry.Status == TransactionStatus.Posted))
        {
            denied = EntryRules.CheckChange(member, entry, EntryAction.Edit, null, today, zone);
        }
        else if (attachment is { InvoiceId: { } invoiceId, TransactionId: null }
            && await db.FindInvoiceAsync(companyId, invoiceId) is { } invoice && (forDelete || invoice.Status == TransactionStatus.Posted))
        {
            denied = InvoiceRules.CheckChange(member, invoice, EntryAction.Edit, null, today, zone);
        }
        else
        {
            return forDelete
                ? new WriteResult(WriteStatus.NotFound, Error: "That entry doesn't exist.")
                : WriteResult.Invalid("transactionId", "Transaction not found.");
        }

        return denied is null ? null : WriteResult.Forbidden(denied);
    }
}
