using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

internal sealed partial class BooksWriter
{
    private const string BelongsToDocument = "This entry belongs to a sales or purchase document. Change the document instead.";
    private const string DocumentChangedElsewhere = "This document was changed elsewhere since you opened it.";

    public Task<WriteResult> CreateInvoiceAsync(SaveInvoiceRequest request) => WriteAsync(async () =>
    {
        if (request.Id == Guid.Empty) return WriteResult.Invalid("id", "A new document needs an id.");

        // By id across companies: only to tell a retry from an id that is already taken.
        if (await db.Invoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == request.Id) is { } saved)
        {
            if (saved.CompanyId != companyId || saved.IsDeleted || saved.CreatedBy != member.UserId)
            {
                return WriteResult.Conflict("That id is already in use.");
            }

            // A device whose reply was lost gets this version for the edit it has waiting. When somebody else changed the
            // document meanwhile, an older version makes that edit a conflict instead of replacing theirs.
            var sent = InvoiceChanges.Read(companyId, request).Draft;
            if (sent is not null) await db.DropUnknownProductsAsync(companyId, sent);
            if (sent is null || !InvoiceChanges.SameContent(saved, sent)) saved.Version--;

            // The reply holds the whole document as it is now, so rights taken away since then count.
            return member.Has(InvoiceRules.ViewPermission(saved.Kind)) || member.Has(InvoiceRules.PermissionFor(saved.Kind, EntryAction.Create))
                ? new WriteResult(WriteStatus.Replayed, saved)
                : WriteResult.Forbidden("You don't have permission to view this document.");
        }

        var (draft, errors) = InvoiceChanges.Read(companyId, request);
        if (draft is null) return WriteResult.Invalid(errors);

        var (company, today) = await CompanyTodayAsync();
        if (InvoiceRules.CheckCreate(member, draft.Kind, draft.Date, today) is { } denied) return WriteResult.Forbidden(denied);

        var write = await db.StageInvoiceAsync(company, draft, existing: null, today, assignNumber: true);
        if (!write.Ok) return Refused(write);

        AuditInvoice(draft, "Create", before: null);
        return new WriteResult(WriteStatus.Created, draft) { Rows = write.Changed };
    });

    public Task<WriteResult> UpdateInvoiceAsync(Guid id, SaveInvoiceRequest request, long? expectedVersion) => WriteAsync(async () =>
    {
        if (await db.FindInvoiceAsync(companyId, id) is not { } invoice)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That document doesn't exist.");
        }

        if (invoice.Status != TransactionStatus.Posted)
        {
            return expectedVersion is null
                ? new WriteResult(WriteStatus.NotFound, Error: "That document was voided.")
                : WriteResult.Conflict("This document was voided elsewhere.");
        }

        var (draft, errors) = InvoiceChanges.Read(companyId, request with { Id = id });
        if (draft is null) return WriteResult.Invalid(errors);
        if (draft.Kind != invoice.Kind) return WriteResult.Invalid("kind", "A document's kind can't be changed.");

        // A device that never got the reply sends the same change again.
        await db.DropUnknownProductsAsync(companyId, draft);
        if (expectedVersion is not null && InvoiceChanges.SameContent(invoice, draft)) return new WriteResult(WriteStatus.Replayed, invoice);

        var (company, today) = await CompanyTodayAsync();
        if (InvoiceRules.CheckChange(member, invoice, EntryAction.Edit, draft.Date, today, company.TimeZoneId) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        if (expectedVersion is { } expected && expected != invoice.Version) return WriteResult.Conflict(DocumentChangedElsewhere);

        var before = SnapshotInvoice(invoice);
        var write = await db.StageInvoiceAsync(company, draft, invoice, today, assignNumber: true);
        if (!write.Ok) return Refused(write);

        AuditInvoice(invoice, "Update", before);
        return new WriteResult(WriteStatus.Saved, invoice) { Rows = write.Changed };
    });

    public Task<WriteResult> VoidInvoiceAsync(Guid id, long? expectedVersion) => WriteAsync(async () =>
    {
        if (await db.FindInvoiceAsync(companyId, id) is not { } invoice)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That document doesn't exist.");
        }

        if (invoice.Status == TransactionStatus.Void && member.Has(InvoiceRules.PermissionFor(invoice.Kind, EntryAction.Delete)))
        {
            return new WriteResult(WriteStatus.Replayed, invoice); // a retried void
        }

        var (company, today) = await CompanyTodayAsync();
        if (InvoiceRules.CheckChange(member, invoice, EntryAction.Delete, null, today, company.TimeZoneId) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        if (expectedVersion is { } expected && expected != invoice.Version) return WriteResult.Conflict(DocumentChangedElsewhere);

        var before = SnapshotInvoice(invoice);
        var write = await db.StageVoidAsync(invoice);
        if (!write.Ok) return Refused(write);

        AuditInvoice(invoice, "Void", before);
        return new WriteResult(WriteStatus.Saved, invoice) { Rows = write.Changed };
    });

    // ---------------- Products ----------------

    public Task<WriteResult> CreateProductAsync(SaveProductRequest request) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.ProductsCreate)) return WriteResult.Forbidden("You don't have permission to add products.");
        if (request.Id is not { } id || id == Guid.Empty) return WriteResult.Invalid("id", "A new product needs an id.");
        if (ProductChanges.Validate(request, today: (await TodayAsync()).Today) is { Count: > 0 } errors) return WriteResult.Invalid(errors);
        if (await db.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id) is { } saved)
        {
            return saved.CompanyId == companyId && !saved.IsDeleted
                ? new WriteResult(WriteStatus.Replayed, saved)
                : WriteResult.Conflict("That id is already in use.");
        }

        var product = new Product { Id = id, CompanyId = companyId, Name = request.Name };
        ProductChanges.Apply(product, request);
        db.Products.Add(product);
        AuditRow(product, "Create", before: null, JsonSerializer.Serialize(ProductChanges.Dto(product)));
        return new WriteResult(WriteStatus.Created, product);
    });

    /// <summary>
    /// Last writer wins (AGENT_PLAN § 6.3), with the replaced values in the audit log. That includes the opening stock,
    /// which changes the stock's value but no account balance (D70). An edit based on an older version can change the
    /// stock details but not turn them off.
    /// </summary>
    public Task<WriteResult> UpdateProductAsync(Guid id, SaveProductRequest request, long? expectedVersion) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.ProductsEdit)) return WriteResult.Forbidden("You don't have permission to edit products.");
        if (await db.Products.SingleOrDefaultAsync(p => p.Id == id && p.CompanyId == companyId && !p.IsDeleted) is not { } product)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That product doesn't exist.");
        }

        if (ProductChanges.Validate(request, today: (await TodayAsync()).Today) is { Count: > 0 } errors) return WriteResult.Invalid(errors);
        var before = JsonSerializer.Serialize(ProductChanges.Dto(product));
        var lost = expectedVersion is { } expected && expected != product.Version;
        // A phone that was updated but has not downloaded yet shows no stock, so an edit there would erase it unseen.
        var unaware = lost && request.TrackStock == false && product.TrackStock;
        ProductChanges.Apply(product, unaware ? request with { TrackStock = null } : request);
        AuditRow(product, lost ? "ConflictLost" : "Update", before, JsonSerializer.Serialize(ProductChanges.Dto(product)));
        return new WriteResult(WriteStatus.Saved, product);
    });

    public Task<WriteResult> DeleteProductAsync(Guid id, long? expectedVersion) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.ProductsDelete)) return WriteResult.Forbidden("You don't have permission to delete products.");
        var product = await db.Products.SingleOrDefaultAsync(p => p.Id == id && p.CompanyId == companyId);
        if (product is null || (product.IsDeleted && expectedVersion is null))
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That product doesn't exist.");
        }

        if (product.IsDeleted) return new WriteResult(WriteStatus.Replayed, product);
        if (expectedVersion is { } expected && expected != product.Version)
        {
            return WriteResult.Conflict("This product was changed elsewhere before deletion.");
        }

        if (await db.CheckDeleteProductAsync(product) is { } inUse) return WriteResult.Conflict(inUse);

        product.IsDeleted = true;
        AuditRow(product, "Delete", JsonSerializer.Serialize(ProductChanges.Dto(product)), after: null);
        return new WriteResult(WriteStatus.Saved, product);
    });

    // ---------------- Helpers ----------------

    private async Task<(Company Company, DateOnly Today)> CompanyTodayAsync()
    {
        var company = await db.Companies.AsNoTracking().SingleAsync(c => c.Id == companyId);
        return (company, CompanyClock.Today(company.TimeZoneId, clock));
    }

    /// <summary>A state that another change caused is a conflict; everything else is something the user can correct.</summary>
    private static WriteResult Refused(InvoiceWrite write) => write.Field == "status"
        ? WriteResult.Conflict(write.Error!)
        : WriteResult.Invalid(write.Field!, write.Error!);

    private static string SnapshotInvoice(Invoice i) => JsonSerializer.Serialize(new
    {
        i.Number,
        i.PartyName,
        Status = i.Status.ToString(),
        Document = InvoiceChanges.ToRequest(i),
    });

    private void AuditInvoice(Invoice invoice, string action, string? before) =>
        AuditRow(invoice, action, before, SnapshotInvoice(invoice));

    private void AuditRow(SyncEntity row, string action, string? before, string? after) =>
        db.AuditLogs.Add(new AuditLog
        {
            CompanyId = companyId,
            EntityType = row.GetType().Name,
            EntityId = row.Id,
            Action = action,
            BeforeJson = before,
            AfterJson = after,
            UserId = member.UserId,
            AtUtc = clock.GetUtcNow().UtcDateTime,
        });
}
