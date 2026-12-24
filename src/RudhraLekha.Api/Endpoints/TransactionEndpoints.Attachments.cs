using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using static RudhraLekha.Api.Endpoints.BookHttpResults;

namespace RudhraLekha.Api.Endpoints;

public static partial class TransactionEndpoints
{
    private static async Task<Results<Created<AttachmentDto>, Ok<AttachmentDto>, ValidationProblem, ProblemHttpResult>> CreateAttachment(
        Guid companyId, HttpRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var member = await access.RequireMemberAsync();

        if (!request.HasFormContentType)
        {
            return Invalid("file", "Expected multipart form data.");
        }

        var form = await request.ReadFormAsync();
        var file = FileStore.UploadedFile(form);
        if (file is null)
        {
            return Invalid("file", "A file is required.");
        }

        if (ReceiptContent.Validate(file.FileName, file.ContentType, file.Length) is { } error)
        {
            return Invalid("file", error);
        }

        // Exactly one of the two says what the file belongs to.
        Guid? transactionId = Guid.TryParse(form["transactionId"].ToString(), out var entryId) ? entryId : null;
        Guid? invoiceId = Guid.TryParse(form["invoiceId"].ToString(), out var documentId) ? documentId : null;
        if (transactionId is null == invoiceId is null)
        {
            return Invalid("transactionId", "Transaction not found.");
        }

        // A device supplies a stable id. Web uploads and older clients can omit it.
        var requested = form.TryGetValue("attachmentId", out var raw);
        var id = Guid.CreateVersion7();
        if (requested && (!Guid.TryParse(raw.ToString(), out id) || id == Guid.Empty))
        {
            return Invalid("attachmentId", "Invalid attachment id.");
        }

        var key = FileStore.NewKey(UploadRules.Extension(file.ContentType));
        var attachment = new Attachment
        {
            Id = id,
            CompanyId = companyId,
            TransactionId = transactionId,
            InvoiceId = invoiceId,
            FileName = file.FileName,
            ContentType = file.ContentType,
            SizeBytes = file.Length,
            StorageKey = key,
        };

        // Copy bytes before claiming a version. A replay, rejection or exception drops only the new file.
        var writer = new BooksWriter(db, clock, companyId, member);
        var result = await FileStore.SaveNewAsync(companyId, key, file,
            () => writer.CreateAttachmentAsync(attachment, requested), static r => r.Status == WriteStatus.Created);
        if (result.Status == WriteStatus.Replayed && result.Row is Attachment existing)
        {
            return await ReplayAttachmentAsync(existing, attachment, member.UserId, file);
        }

        return result.Status == WriteStatus.Created
            ? TypedResults.Created($"/api/companies/{companyId}/attachments/{id}", BookDtos.Attachment(attachment))
            : CreateFailure<AttachmentDto>(result);
    }

    private static async Task<Results<Created<AttachmentDto>, Ok<AttachmentDto>, ValidationProblem, ProblemHttpResult>> ReplayAttachmentAsync(
        Attachment saved, Attachment sent, Guid userId, IFormFile file)
    {
        if (saved.CompanyId == sent.CompanyId && saved.TransactionId == sent.TransactionId && saved.InvoiceId == sent.InvoiceId && !saved.IsDeleted
            && saved.CreatedBy == userId && saved.FileName == file.FileName && saved.SizeBytes == file.Length
            && string.Equals(saved.ContentType, file.ContentType, StringComparison.OrdinalIgnoreCase)
            && saved.StorageKey is { } key && FileStore.StoragePath(sent.CompanyId, key) is { } path && File.Exists(path))
        {
            await using var upload = file.OpenReadStream();
            if (await ReceiptContent.MatchesAsync(upload, await File.ReadAllBytesAsync(path), CancellationToken.None))
            {
                return TypedResults.Ok(BookDtos.Attachment(saved));
            }
        }

        return Conflict("That id is already in use.");
    }

    private static async Task<IResult> GetAttachment(Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        var attachment = await db.Attachments.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId && !a.IsDeleted);
        if (attachment is null
            || await ViewPermissionAsync(db, companyId, attachment.TransactionId, attachment.InvoiceId) is not { } permission)
        {
            return TypedResults.NotFound();
        }

        if (!member.Has(permission))
        {
            return Forbidden("You don't have permission to view this entry.");
        }

        var storagePath = FileStore.StoragePath(companyId, attachment.StorageKey ?? attachment.Id.ToString());
        return storagePath is not null && File.Exists(storagePath)
            ? TypedResults.File(await File.ReadAllBytesAsync(storagePath), attachment.ContentType, attachment.FileName)
            : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<List<AttachmentDto>>, NotFound, ProblemHttpResult>> ListAttachments(
        Guid companyId, CompanyAccess access, PostgresDbContext db, Guid? transactionId, Guid? invoiceId)
    {
        var member = await access.RequireMemberAsync();
        if (await ViewPermissionAsync(db, companyId, transactionId, invoiceId) is not { } permission)
        {
            return TypedResults.NotFound();
        }

        if (!member.Has(permission))
        {
            return Forbidden("You don't have permission to view this entry.");
        }

        var attachments = await db.Attachments.AsNoTracking()
            .Where(a => a.CompanyId == companyId && a.TransactionId == transactionId && a.InvoiceId == invoiceId && !a.IsDeleted)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ToListAsync();
        return TypedResults.Ok(attachments.Select(BookDtos.Attachment).ToList());
    }

    /// <summary>What a member needs to see files of this entry or document, or null when there is no such thing here.</summary>
    private static async Task<string?> ViewPermissionAsync(PostgresDbContext db, Guid companyId, Guid? transactionId, Guid? invoiceId) =>
        (transactionId, invoiceId) switch
        {
            ({ } id, null) => await FindAsync(db, companyId, id) is { } entry ? EntryRules.ViewPermissionFor(entry.Type) : null,
            (null, { } id) => await db.FindInvoiceAsync(companyId, id) is { } invoice ? InvoiceRules.ViewPermission(invoice.Kind) : null,
            _ => null,
        };

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> DeleteAttachment(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        return DeleteResult(await writer.DeleteAttachmentAsync(id, replayDeleted: false));
    }
}
