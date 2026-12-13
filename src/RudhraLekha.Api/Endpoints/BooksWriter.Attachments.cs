using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

internal sealed partial class BooksWriter
{
    public Task<WriteResult> CreateAttachmentAsync(Attachment attachment, bool canReplay) => WriteAsync(async () =>
    {
        if (attachment.TransactionId is not { } id || await FindTransactionAsync(id) is not { Status: TransactionStatus.Posted } entry)
        {
            return WriteResult.Invalid("transactionId", "Transaction not found.");
        }

        var (zone, today) = await TodayAsync();
        if (EntryRules.CheckChange(member, entry, EntryAction.Edit, null, today, zone) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        // Resolve a simultaneous retry before checking the limit, even when the original took the last slot.
        if (canReplay && await db.Attachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attachment.Id) is { } saved)
        {
            return saved.CompanyId == companyId && saved.TransactionId == id && saved.CreatedBy == member.UserId && !saved.IsDeleted
                ? new WriteResult(WriteStatus.Replayed, saved)
                : WriteResult.Conflict("That id is already in use.");
        }

        var count = await db.Attachments.CountAsync(a => a.CompanyId == companyId && a.TransactionId == id && !a.IsDeleted);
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

        if (attachment.TransactionId is not { } txnId || await FindTransactionAsync(txnId) is not { } txn)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That entry doesn't exist.");
        }

        var (zone, today) = await TodayAsync();
        if (EntryRules.CheckChange(member, txn, EntryAction.Edit, null, today, zone) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        attachment.IsDeleted = true;
        return new WriteResult(WriteStatus.Saved, attachment);
    });
}
