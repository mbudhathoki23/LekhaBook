using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

/// <summary>
/// Device sync (AGENT_PLAN § 6, D17). Push goes through <see cref="BooksWriter"/>, so a device can't do anything
/// an online save couldn't. A refused item is reported inside a 200 response: devices treat HTTP 403 as "you were
/// removed from this company" and wipe its data, so only the membership check may return it.
/// </summary>
public static class SyncEndpoints
{
    private const int MaxPullRows = 1000;

    private static readonly JsonSerializerOptions Json = SyncProtocol.CreateJsonOptions();

    public static void MapSyncEndpoints(this IEndpointRouteBuilder app)
    {
        var company = app.MapGroup("/api/companies/{companyId:guid}/sync").RequireAuthorization().RequireCompanyMember();

        company.MapPost("/push", Push).AllowWhenReadOnly(); // refuses item by item itself
        company.MapGet("/pull", Pull);
    }

    // ---------------- Push ----------------

    private static async Task<Results<Ok<PushResponse>, ValidationProblem>> Push(
        Guid companyId, PushRequest request, CompanyAccess access, PostgresDbContext db, IConfiguration config,
        TimeProvider clock, ILoggerFactory logs)
    {
        if (request.Items is null || request.Items.Count > SyncProtocol.MaxPushItems)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["items"] = [$"Send at most {SyncProtocol.MaxPushItems} items."] });
        }

        var member = await access.RequireMemberAsync();
        if (await PlanReadOnly.IsReadOnlyAsync(db, member, config, clock))
        {
            // Answered per item, not with an error: the device keeps each change queued, still downloads, and
            // sends them again once the plan is renewed.
            return TypedResults.Ok(new PushResponse(
                request.Items.Select(item => Refused(item, BillingCatalog.ReadOnlyMessage)).ToList()));
        }

        var writer = new BooksWriter(db, clock, companyId, member);
        var results = new List<PushItemResult>(request.Items.Count);
        var refusedProducts = new List<string>();

        // In order, each saved on its own: one refused item must not undo or smuggle in another.
        foreach (var item in request.Items)
        {
            db.ChangeTracker.Clear();
            if (item?.EntityType == SyncEntityType.Invoice
                && refusedProducts.Exists(id => item.Payload?.Contains(id, StringComparison.OrdinalIgnoreCase) == true))
            {
                // Saved now, it would lose the link that moves the product's stock (D70). The device sends it again.
                results.Add(Refused(item, "A new product on this document was not accepted. Correct or discard the product first."));
                continue;
            }

            try
            {
                results.Add(Result(item, await ApplyAsync(writer, item)));
            }
            catch (JsonException)
            {
                results.Add(Refused(item, "The change couldn't be read."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logs.CreateLogger("RudhraLekha.Sync").LogError(ex, "Push item failed for company {CompanyId}", companyId);
                results.Add(Refused(item, "The server couldn't save this change."));
            }

            if (!results[^1].Ok && NewProductId(item) is { } refused) refusedProducts.Add(refused);
        }

        return TypedResults.Ok(new PushResponse(results));
    }

    private static async Task<WriteResult> ApplyAsync(BooksWriter writer, PushItem? item)
    {
        switch (item?.EntityType, item?.Operation)
        {
            case (SyncEntityType.Transaction, SyncOperation.Create):
                var create = Read<CreateTransactionRequest>(item);
                // Without its own id a retried push would add the entry twice.
                return create.Id is null || create.Id == Guid.Empty
                    ? WriteResult.Invalid("id", "A new entry needs an id.")
                    : await writer.CreateTransactionAsync(create);

            case (SyncEntityType.Transaction, SyncOperation.Update):
                var update = Read<SyncUpdatePayload>(item);
                return update.Entry is null
                    ? WriteResult.Invalid("entry", "The change is missing.")
                    : await writer.UpdateTransactionAsync(update.Id, update.Entry, item.BaseVersion);

            case (SyncEntityType.Transaction, SyncOperation.Void):
                return await writer.VoidTransactionAsync(Read<SyncVoidPayload>(item).Id, item.BaseVersion);

            case (SyncEntityType.PartyCategory, SyncOperation.Create):
                var category = Read<SavePartyCategoryRequest>(item);
                return category.Id is null || category.Id == Guid.Empty
                    ? WriteResult.Invalid("id", "A new category needs an id.")
                    : await writer.CreateCategoryAsync(category);

            case (SyncEntityType.Party, SyncOperation.Create):
                var partyCreate = Read<SavePartyRequest>(item);
                return partyCreate.Id is null || partyCreate.Id == Guid.Empty
                    ? WriteResult.Invalid("id", "A new party needs an id.")
                    : await writer.CreatePartyAsync(partyCreate);

            case (SyncEntityType.Party, SyncOperation.Update):
                var partyUpdate = Read<SyncPartyUpdatePayload>(item);
                return partyUpdate.Party is null
                    ? WriteResult.Invalid("party", "The change is missing.")
                    : await writer.UpdatePartyAsync(partyUpdate.Id, partyUpdate.Party, item.BaseVersion);

            case (SyncEntityType.Party, SyncOperation.Delete):
                return await writer.DeletePartyAsync(Read<SyncDeletePayload>(item).Id, item.BaseVersion);

            case (SyncEntityType.MoneyAccount, SyncOperation.Create):
                var accountCreate = Read<SaveMoneyAccountRequest>(item);
                return accountCreate.Id is null || accountCreate.Id == Guid.Empty
                    ? WriteResult.Invalid("id", "A new account needs an id.")
                    : await writer.CreateMoneyAccountAsync(accountCreate);

            case (SyncEntityType.MoneyAccount, SyncOperation.Update):
                var accountUpdate = Read<SyncMoneyAccountUpdatePayload>(item);
                return accountUpdate.Account is null
                    ? WriteResult.Invalid("account", "The change is missing.")
                    : await writer.UpdateMoneyAccountAsync(accountUpdate.Id, accountUpdate.Account, item.BaseVersion);

            case (SyncEntityType.MoneyAccount, SyncOperation.Delete):
                return await writer.DeleteMoneyAccountAsync(Read<SyncDeletePayload>(item).Id, item.BaseVersion);

            case (SyncEntityType.Category, SyncOperation.Create):
                var head = Read<SaveCategoryRequest>(item);
                return head.Id == Guid.Empty
                    ? WriteResult.Invalid("id", "A new category needs an id.")
                    : await writer.CreateHeadCategoryAsync(head, CategoryAudit.FullAccount);

            case (SyncEntityType.Adjustment, SyncOperation.Create):
                var adj = Read<SyncAdjustmentPayload>(item);
                return adj.Adjustment is null || adj.Adjustment.Id == Guid.Empty
                    ? WriteResult.Invalid("id", "An adjustment needs an id.")
                    : await writer.CreateAdjustmentAsync(adj.AccountId, adj.Adjustment);

            case (SyncEntityType.Invoice, SyncOperation.Create):
                return await writer.CreateInvoiceAsync(Read<SaveInvoiceRequest>(item));

            case (SyncEntityType.Invoice, SyncOperation.Update):
                var invoiceUpdate = Read<SyncInvoiceUpdatePayload>(item);
                return invoiceUpdate.Invoice is null
                    ? WriteResult.Invalid("invoice", "The change is missing.")
                    : await writer.UpdateInvoiceAsync(invoiceUpdate.Id, invoiceUpdate.Invoice, item.BaseVersion);

            case (SyncEntityType.Invoice, SyncOperation.Void):
                return await writer.VoidInvoiceAsync(Read<SyncVoidPayload>(item).Id, item.BaseVersion);

            case (SyncEntityType.Product, SyncOperation.Create):
                return await writer.CreateProductAsync(Read<SaveProductRequest>(item));

            case (SyncEntityType.Product, SyncOperation.Update):
                var productUpdate = Read<SyncProductUpdatePayload>(item);
                return productUpdate.Product is null
                    ? WriteResult.Invalid("product", "The change is missing.")
                    : await writer.UpdateProductAsync(productUpdate.Id, productUpdate.Product, item.BaseVersion);

            case (SyncEntityType.Product, SyncOperation.Delete):
                return await writer.DeleteProductAsync(Read<SyncDeletePayload>(item).Id, item.BaseVersion);

            case (SyncEntityType.Attachment, SyncOperation.Delete):
                return await writer.DeleteAttachmentAsync(Read<SyncDeletePayload>(item).Id, replayDeleted: true);

            default:
                // Attachments in particular: their rows come only from the upload endpoint, which names the file.
                return WriteResult.Invalid("entityType", "This kind of change can't be synced.");
        }
    }

    private static string? NewProductId(PushItem? item)
    {
        if (item is not { EntityType: SyncEntityType.Product, Operation: SyncOperation.Create }) return null;
        try
        {
            return Read<SaveProductRequest>(item).Id?.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static T Read<T>(PushItem item)
        where T : class =>
        JsonSerializer.Deserialize<T>(item.Payload ?? "null", Json) ?? throw new JsonException("Empty payload.");

    private static PushItemResult Result(PushItem? item, WriteResult write)
    {
        // The device looks for "Conflict" to keep the change for review.
        var error = write.Ok ? null : write.Status == WriteStatus.Conflict ? $"Conflict: {write.Error}" : write.Error;
        return new PushItemResult(item?.IdempotencyKey ?? string.Empty, write.Ok, error, (write.Row as Invoice)?.Number, write.Row?.Version);
    }

    private static PushItemResult Refused(PushItem? item, string error) =>
        new(item?.IdempotencyKey ?? string.Empty, Ok: false, error, FinalVoucherNo: null, Version: null);

    // ---------------- Pull ----------------

    /// <summary>
    /// Every member gets the whole company's rows: balances computed on a device must be complete (plan § 4.2).
    /// </summary>
    private static async Task<Results<Ok<PullResponse>, ProblemHttpResult>> Pull(
        Guid companyId, PostgresDbContext db, long since = 0, int take = SyncProtocol.DefaultPullSize, int schema = 1)
    {
        // An older app stops at the first row it doesn't know. Say so, and never with 403: that wipes its books (D56).
        if (schema < 2 && await HasDocumentsAsync(db, companyId, since))
        {
            return TypedResults.Problem(
                "Update the app to keep syncing. This business now has sales, purchases or products that this version can't read.",
                statusCode: StatusCodes.Status426UpgradeRequired);
        }

        // This one would read the product but drop its stock details, and never ask for them again once updated (D70).
        if (schema < 3 && await HasStockAsync(db, companyId, since))
        {
            return TypedResults.Problem(
                "Update the app to keep syncing. This business now keeps stock, which this version can't read.",
                statusCode: StatusCodes.Status426UpgradeRequired);
        }

        take = Math.Clamp(take, 1, MaxPullRows);

        // Read the latest version first. Versions follow commit order, so everything up to it is visible below;
        // a write that commits meanwhile has a higher one and is left for the next pull.
        var latest = await db.CompanySyncStates.AsNoTracking()
            .Where(s => s.CompanyId == companyId)
            .Select(s => s.LastVersion)
            .SingleOrDefaultAsync();

        var rows = new List<PulledRow>();
        await AddAsync(rows, db.Accounts, SyncEntityType.Account, companyId, since, latest, take);
        await AddAsync(rows, db.PartyCategories, SyncEntityType.PartyCategory, companyId, since, latest, take);
        await AddAsync(rows, db.Products, SyncEntityType.Product, companyId, since, latest, take);
        await AddAsync(rows, db.Invoices, SyncEntityType.Invoice, companyId, since, latest, take);
        await AddAsync(rows, db.Transactions, SyncEntityType.Transaction, companyId, since, latest, take);
        await AddAsync(rows, db.Attachments, SyncEntityType.Attachment, companyId, since, latest, take);

        // One page across all tables, so the cursor never passes a row that wasn't sent.
        var page = rows.OrderBy(r => r.Version).Take(take).ToList();
        var cursor = page.Count == take ? page[^1].Version : Math.Max(latest, since);
        return TypedResults.Ok(new PullResponse(cursor, page));
    }

    /// <summary>Whether anything changed after <paramref name="since"/> that a schema 1 client can't read.</summary>
    private static async Task<bool> HasDocumentsAsync(PostgresDbContext db, Guid companyId, long since) =>
        await db.Invoices.AnyAsync(x => x.CompanyId == companyId && x.Version > since)
        || await db.Products.AnyAsync(x => x.CompanyId == companyId && x.Version > since)
        || await db.Transactions.AnyAsync(x => x.CompanyId == companyId && x.Version > since && x.InvoiceId != null)
        || await db.Attachments.AnyAsync(x => x.CompanyId == companyId && x.Version > since && x.InvoiceId != null)
        || await db.Accounts.AnyAsync(x => x.CompanyId == companyId && x.Version > since && x.Type == AccountType.Tax);

    /// <summary>Whether a product with stock details changed after <paramref name="since"/>, which a schema 2 client can't read.</summary>
    private static Task<bool> HasStockAsync(PostgresDbContext db, Guid companyId, long since) =>
        db.Products.AnyAsync(p => p.CompanyId == companyId && p.Version > since
            && (p.TrackStock || p.OpeningQuantity != 0 || p.OpeningRate != 0 || p.OpeningAsOf != null));

    private static async Task AddAsync<T>(
        List<PulledRow> rows, IQueryable<T> table, string name, Guid companyId, long since, long latest, int take)
        where T : SyncEntity
    {
        var changed = await table.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.Version > since && x.Version <= latest)
            .OrderBy(x => x.Version)
            .Take(take)
            .ToListAsync();

        rows.AddRange(changed.Select(x => new PulledRow(
            name, x.Id, x.Version, x.UpdatedAtUtc, x.UpdatedBy, x.UpdatedOnDevice, x.IsDeleted, JsonSerializer.Serialize(x))));
    }
}
