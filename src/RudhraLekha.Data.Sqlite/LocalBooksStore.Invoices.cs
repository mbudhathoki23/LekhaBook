using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

/// <summary>
/// Sales and purchase documents on the device. The same staging runs on the server (<see cref="InvoiceQueries"/>).
/// In local mode the device also numbers them; otherwise they stay provisional until the server does (D54).
/// </summary>
public sealed partial class LocalBooksStore
{
    private const string BelongsToDocument = "This entry belongs to a sales or purchase document. Change the document instead.";

    public async Task<LocalResult<List<InvoiceSummaryDto>>> GetInvoicesAsync(
        Guid companyId, IReadOnlyCollection<InvoiceKind> visible, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var converted = await db.ConversionsAsync(companyId, ct: ct);
        var rows = await db.InvoiceHeadersAsync(companyId, visible, ct);
        return LocalResult<List<InvoiceSummaryDto>>.Success(
            rows.Select(i => InvoiceChanges.Summary(i, converted.TryGetValue(i.Id, out var target) ? target : null)).ToList());
    }

    public async Task<LocalResult<InvoiceDto>> GetInvoiceAsync(
        Guid companyId, Guid id, IReadOnlyCollection<InvoiceKind> visible, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.FindInvoiceAsync(companyId, id, ct) is not { } invoice) return LocalResult<InvoiceDto>.NotFound();
        return visible.Contains(invoice.Kind)
            ? LocalResult<InvoiceDto>.Success(await InvoiceDtoAsync(db, invoice, ct))
            : LocalResult<InvoiceDto>.Forbidden("You don't have permission to view this document.");
    }

    public async Task<LocalResult<InvoiceDto>> AddInvoiceAsync(
        Guid companyId, SaveInvoiceRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        if (request.Id == Guid.Empty) request = request with { Id = Guid.CreateVersion7() };
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<InvoiceDto>.UserChanged();
        if (await db.Invoices.SingleOrDefaultAsync(i => i.Id == request.Id, ct) is { } saved)
        {
            return saved.CompanyId == companyId && !saved.IsDeleted && saved.CreatedBy == userId
                ? LocalResult<InvoiceDto>.Success(await InvoiceDtoAsync(db, saved, ct))
                : LocalResult<InvoiceDto>.Conflict("That id is already in use.");
        }

        return await SaveInvoiceAsync(db, companyId, request, null, userId, enqueueOutbox, ct);
    }

    public async Task<LocalResult<InvoiceDto>> UpdateInvoiceAsync(
        Guid companyId, Guid id, SaveInvoiceRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<InvoiceDto>.UserChanged();
        if (await db.FindInvoiceAsync(companyId, id, ct) is not { } invoice)
        {
            return LocalResult<InvoiceDto>.NotFound("That document doesn't exist.");
        }

        if (invoice.Status != TransactionStatus.Posted) return LocalResult<InvoiceDto>.NotFound("That document was voided.");
        return request.Kind == invoice.Kind.ToString()
            ? await SaveInvoiceAsync(db, companyId, request with { Id = id }, invoice, userId, enqueueOutbox, ct)
            : LocalResult<InvoiceDto>.BadRequest("A document's kind can't be changed.");
    }

    private async Task<LocalResult<InvoiceDto>> SaveInvoiceAsync(
        SqliteDbContext db, Guid companyId, SaveInvoiceRequest request, Invoice? existing, Guid userId, bool enqueueOutbox, CancellationToken ct)
    {
        var (draft, errors) = InvoiceChanges.Read(companyId, request);
        if (draft is null) return LocalResult<InvoiceDto>.BadRequest(JoinErrors(errors));
        if (await db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted, ct) is not { } company)
        {
            return LocalResult<InvoiceDto>.NotFound();
        }

        var today = CompanyClock.Today(company.TimeZoneId, _clock);
        var write = await db.StageInvoiceAsync(company, draft, existing, today, assignNumber: !enqueueOutbox, ct);
        if (!write.Ok) return Refused<InvoiceDto>(write);

        var invoice = write.Invoice!;
        Stamp(db, write.Changed, userId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            var payload = InvoiceChanges.ToRequest(invoice);
            if (existing is null) OutboxWriter.Add(db, invoice, SyncEntityType.Invoice, SyncOperation.Create, payload);
            else await OutboxWriter.EditAsync(db, invoice, SyncEntityType.Invoice, payload, new SyncInvoiceUpdatePayload(invoice.Id, payload), ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<InvoiceDto>.Success(await InvoiceDtoAsync(db, invoice, ct), existing is null ? 201 : 200);
    }

    public async Task<LocalResult<bool>> VoidInvoiceAsync(Guid companyId, Guid id, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<bool>.UserChanged();
        if (await db.FindInvoiceAsync(companyId, id, ct) is not { } invoice)
        {
            return LocalResult<bool>.NotFound("That document doesn't exist.");
        }

        if (invoice.Status == TransactionStatus.Void) return LocalResult<bool>.Success(true, 204);
        var write = await db.StageVoidAsync(invoice, ct);
        if (!write.Ok) return Refused<bool>(write);

        Stamp(db, write.Changed, userId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox) await OutboxWriter.RemoveAsync(db, invoice, SyncEntityType.Invoice, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<bool>.Success(true, 204);
    }

    // ---------------- Products ----------------

    public async Task<LocalResult<List<ProductDto>>> GetProductsAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var products = await db.ProductsAsync(companyId, ct);
        return LocalResult<List<ProductDto>>.Success(products.Select(ProductChanges.Dto).ToList());
    }

    public async Task<LocalResult<ProductDto>> AddProductAsync(
        Guid companyId, SaveProductRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<ProductDto>.UserChanged();
        if (ProductChanges.Validate(request, today: await CompanyTodayAsync(db, companyId, ct)) is { Count: > 0 } errors)
        {
            return LocalResult<ProductDto>.BadRequest(JoinErrors(errors));
        }

        if (await db.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct) is { } saved)
        {
            return saved.CompanyId == companyId && !saved.IsDeleted
                ? LocalResult<ProductDto>.Success(ProductChanges.Dto(saved))
                : LocalResult<ProductDto>.Conflict("That id is already in use.");
        }

        var product = new Product { Id = id, CompanyId = companyId, Name = request.Name };
        ProductChanges.Apply(product, request);
        StampCreated(product, UtcNow, userId);
        db.Products.Add(product);
        if (enqueueOutbox) OutboxWriter.Add(db, product, SyncEntityType.Product, SyncOperation.Create, request with { Id = id });
        await db.SaveChangesAsync(ct);
        return LocalResult<ProductDto>.Success(ProductChanges.Dto(product), 201);
    }

    public async Task<LocalResult<ProductDto>> UpdateProductAsync(
        Guid companyId, Guid id, SaveProductRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<ProductDto>.UserChanged();
        if (ProductChanges.Validate(request, today: await CompanyTodayAsync(db, companyId, ct)) is { Count: > 0 } errors)
        {
            return LocalResult<ProductDto>.BadRequest(JoinErrors(errors));
        }

        if (await db.Products.SingleOrDefaultAsync(p => p.Id == id && p.CompanyId == companyId && !p.IsDeleted, ct) is not { } product)
        {
            return LocalResult<ProductDto>.NotFound();
        }

        ProductChanges.Apply(product, request);
        Stamp(db, [product], userId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            var payload = request with { Id = id };
            await OutboxWriter.EditAsync(db, product, SyncEntityType.Product, payload, new SyncProductUpdatePayload(id, payload), ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<ProductDto>.Success(ProductChanges.Dto(product));
    }

    public async Task<LocalResult<bool>> DeleteProductAsync(Guid companyId, Guid id, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<bool>.UserChanged();
        if (await db.Products.SingleOrDefaultAsync(p => p.Id == id && p.CompanyId == companyId && !p.IsDeleted, ct) is not { } product)
        {
            return LocalResult<bool>.NotFound();
        }

        if (await db.CheckDeleteProductAsync(product, ct) is { } inUse) return LocalResult<bool>.Conflict(inUse);

        product.IsDeleted = true;
        Stamp(db, [product], userId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox) await OutboxWriter.RemoveAsync(db, product, SyncEntityType.Product, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<bool>.Success(true, 204);
    }

    // ---------------- Stock ----------------

    /// <summary>What the stock reports are worked out from (D71).</summary>
    public async Task<StockBooks> GetStockAsync(
        Guid companyId, DateOnly? to, Guid? productId = null, bool withDocuments = true, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.StockAsync(companyId, to, productId, withDocuments, ct);
    }

    public async Task<bool> IsProductOnDocumentsAsync(Guid companyId, Guid productId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.IsProductOnDocumentsAsync(companyId, productId, ct);
    }

    // ---------------- Helpers ----------------

    private void Stamp(SqliteDbContext db, IEnumerable<SyncEntity> rows, Guid userId)
    {
        var now = UtcNow;
        foreach (var row in rows)
        {
            if (db.Entry(row).State == EntityState.Added)
            {
                StampCreated(row, now, userId);
                continue;
            }

            row.UpdatedAtUtc = now;
            row.UpdatedBy = userId;
        }
    }

    private static async Task<InvoiceDto> InvoiceDtoAsync(SqliteDbContext db, Invoice invoice, CancellationToken ct) =>
        InvoiceChanges.Dto(invoice, invoice.Kind.IsProforma()
            && (await db.ConversionsAsync(invoice.CompanyId, invoice.Id, ct)).TryGetValue(invoice.Id, out var target) ? target : null);

    private static LocalResult<T> Refused<T>(InvoiceWrite write) => write.Field == "status"
        ? LocalResult<T>.Conflict(write.Error!)
        : LocalResult<T>.BadRequest(write.Error!);
}
