using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

public static partial class CompanyEndpoints
{
    /// <summary>
    /// Upgrades an offline local company into a synced online company, preserving client UUIDs so all account
    /// and transaction links stay intact. Idempotent by CompanyId so a retry after a network drop never duplicates data.
    /// </summary>
    private static async Task<Results<Created<MigrateOfflineCompanyResponse>, Ok<MigrateOfflineCompanyResponse>, ValidationProblem, ProblemHttpResult, UnauthorizedHttpResult>> MigrateOfflineCompany(
        MigrateOfflineCompanyRequest request, HttpContext http, AuthDbContext auth, PostgresDbContext db, IConfiguration config, TimeProvider clock)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.FindAsync(userId) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        if (request.CompanyId == Guid.Empty)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["companyId"] = ["A company id is required."] });
        }

        if (Invalid(request.Name, BookFieldLimits.Name, "name") is { } nameProblem)
        {
            return nameProblem;
        }

        if (!string.IsNullOrWhiteSpace(request.Calendar) && ParseCalendar(request.Calendar) is null)
        {
            return CalendarProblem();
        }

        Task<Company?> FindCompanyAsync() => db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == request.CompanyId);
        if (await FindCompanyAsync() is { } existing)
        {
            return await MergeMigrationAsync(db, existing, request, userId, config, clock);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var (books, errors) = OfflineSnapshot.Read(request, SnapshotPurpose.FirstUpload, userId, now);
        if (books is null) return TypedResults.ValidationProblem(errors);

        // A record-ID preflight would still race the insert. The transaction and primary keys
        // decide which upload wins, including when two companies claim the same record ID.
        var company = books.Company;
        var owner = NewOwner(company, user);
        var audit = MigrationAudit(company, userId, now, new
        {
            company.Name,
            Accounts = books.Accounts.Count,
            Transactions = books.Transactions.Count,
            Invoices = books.Invoices.Count,
        });
        ProblemHttpResult? blocked;
        try
        {
            blocked = await SaveNewCompanyAsync(db, config, clock, books, owner, audit);
        }
        catch (DbUpdateException ex) when (BooksWriter.IsRecordIdConflict(ex))
        {
            db.ChangeTracker.Clear();
            blocked = MigrationIdConflict();
        }

        if (blocked is not null)
        {
            // Another request may have created this company while the quota check or insert waited.
            // Recheck ownership and all retry rules before accepting it as a replay.
            if (await FindCompanyAsync() is { } created)
            {
                return await MergeMigrationAsync(db, created, request, userId, config, clock);
            }

            return blocked;
        }

        return TypedResults.Created($"/api/companies/{company.Id}", new MigrateOfflineCompanyResponse(
            Summary(owner, company.Name, company.Calendar),
            books.Accounts.Count(a => !a.IsDeleted),
            books.Transactions.Count(t => !t.IsDeleted),
            AlreadyExisted: false));
    }

    private static ProblemHttpResult MigrationIdConflict() =>
        TypedResults.Problem("One or more record ids already exist on the server.", statusCode: StatusCodes.Status409Conflict);

    private static AuditLog MigrationAudit(Company company, Guid userId, DateTime now, object details) => new()
    {
        CompanyId = company.Id,
        EntityType = nameof(Company),
        EntityId = company.Id,
        Action = "MigrateOffline",
        AfterJson = System.Text.Json.JsonSerializer.Serialize(details),
        UserId = userId,
        AtUtc = now,
    };

    /// <summary>
    /// Adds what the first upload did not have. A record already there takes the device's values only if nobody has
    /// changed it on the server since (it has no audit entry of its own).
    /// </summary>
    private static async Task<Results<Created<MigrateOfflineCompanyResponse>, Ok<MigrateOfflineCompanyResponse>, ValidationProblem, ProblemHttpResult, UnauthorizedHttpResult>> MergeMigrationAsync(
        PostgresDbContext db, Company company, MigrateOfflineCompanyRequest request, Guid userId,
        IConfiguration config, TimeProvider clock)
    {
        var owner = await db.CompanyMembers.AsNoTracking()
            .SingleOrDefaultAsync(m => m.CompanyId == company.Id && m.UserId == userId && m.Status == MemberStatus.Active);
        if (owner is not { Role: CompanyRole.Owner })
        {
            return TypedResults.Problem("That company id is already in use.", statusCode: StatusCodes.Status409Conflict);
        }

        // This route has no {companyId}, so the view-only gate does not see it.
        if (await PlanReadOnly.IsReadOnlyAsync(db, owner, config, clock))
        {
            return BillingEndpoints.PaymentRequired(BillingCatalog.ReadOnlyMessage);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var (books, errors) = OfflineSnapshot.Read(request, SnapshotPurpose.RetryUpload, userId, now);
        if (books is null) return TypedResults.ValidationProblem(errors);

        try
        {
            var merged = await db.MergeWithVersionsAsync(company.Id, userId, now,
                () => StageMigrationAsync(db, company, userId, books, now));
            if (!merged) return MigrationIdConflict();
        }
        catch (DbUpdateException ex) when (BooksWriter.IsRecordIdConflict(ex))
        {
            return MigrationIdConflict();
        }

        return TypedResults.Ok(new MigrateOfflineCompanyResponse(
            Summary(owner, company.Name, company.Calendar),
            await db.Accounts.CountAsync(a => a.CompanyId == company.Id && !a.IsDeleted),
            await db.Transactions.CountAsync(t => t.CompanyId == company.Id && !t.IsDeleted),
            AlreadyExisted: true));
    }

    private static async Task<IReadOnlyList<SyncEntity>?> StageMigrationAsync(
        PostgresDbContext db, Company company, Guid userId, CompanyBooks books, DateTime now)
    {
        var categoryIds = books.Categories.Select(c => c.Id).ToList();
        var accountIds = books.Accounts.Select(a => a.Id).ToList();
        var transactionIds = books.Transactions.Select(t => t.Id).ToList();
        var haveCategories = await db.PartyCategories.Where(c => categoryIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id);
        var haveAccounts = await db.Accounts.Where(a => accountIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id);
        var haveTransactions = await db.Transactions.Where(t => transactionIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id);
        var productIds = books.Products.Select(p => p.Id).ToList();
        var invoiceIds = books.Invoices.Select(i => i.Id).ToList();
        var haveProducts = await db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id);
        var haveInvoices = await db.Invoices.Where(i => invoiceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id);
        if (haveCategories.Values.Any(c => c.CompanyId != company.Id) || haveAccounts.Values.Any(a => a.CompanyId != company.Id)
            || haveTransactions.Values.Any(t => t.CompanyId != company.Id)
            || haveProducts.Values.Any(p => p.CompanyId != company.Id) || haveInvoices.Values.Any(i => i.CompanyId != company.Id))
        {
            return null;
        }

        var allIds = categoryIds.Concat(accountIds).Concat(transactionIds).Concat(productIds).Concat(invoiceIds).ToList();
        var editedHere = (await db.AuditLogs.Where(l => l.CompanyId == company.Id && allIds.Contains(l.EntityId))
            .Select(l => l.EntityId).ToListAsync()).ToHashSet();
        var hasSystem = await db.Accounts.AnyAsync(a => a.CompanyId == company.Id && a.Type == AccountType.System && !a.IsDeleted);
        var changed = new List<SyncEntity>();

        Merge(books.Categories, haveCategories);
        Merge(books.Accounts, haveAccounts, a => a.Type != AccountType.System || !hasSystem);
        Merge(books.Products, haveProducts);
        await MergeInvoicesAsync();
        Merge(books.Transactions, haveTransactions);

        if (changed.Count > 0)
        {
            db.AuditLogs.Add(MigrationAudit(company, userId, now, new { Merged = changed.Count }));
        }

        return changed;

        async Task MergeInvoicesAsync()
        {
            foreach (var incoming in books.Invoices)
            {
                if (haveInvoices.TryGetValue(incoming.Id, out var current))
                {
                    if (editedHere.Contains(current.Id)) continue;
                    var sameLines = InvoiceChanges.SameContent(current, incoming);
                    if (ApplyDeviceValues(db, current, incoming) | !sameLines) changed.Add(current);
                    if (!sameLines) db.ReplaceLines(current, incoming.Lines);
                    continue;
                }

                // The server may have given this number to a document added online since the first upload.
                var (kind, year) = (incoming.Kind, incoming.FiscalYear!.Value);
                var numbers = db.Invoices.Where(i => i.CompanyId == company.Id && i.Kind == kind && i.FiscalYear == year);
                if (await numbers.AnyAsync(i => i.Sequence == incoming.Sequence))
                {
                    var last = Math.Max(await numbers.MaxAsync(i => i.Sequence) ?? 0,
                        books.Invoices.Where(i => i.Kind == kind && i.FiscalYear == year).Max(i => i.Sequence) ?? 0);
                    InvoiceQueries.SetNumber(incoming, year, last + 1, company.FiscalYearStartMonth);
                    foreach (var entry in books.Transactions.Where(t => t.InvoiceId == incoming.Id)) entry.VoucherNo = incoming.Number!;
                }

                // The proforma was also converted online. Both documents are real entries, but only one can be its conversion.
                if (incoming.SourceInvoiceId is { } source && await db.Invoices.AnyAsync(i => i.CompanyId == company.Id
                    && i.SourceInvoiceId == source && i.Status == TransactionStatus.Posted && !i.IsDeleted))
                {
                    incoming.SourceInvoiceId = null;
                }

                db.Add(incoming);
                changed.Add(incoming);
            }
        }

        void Merge<T>(IReadOnlyList<T> rows, Dictionary<Guid, T> existing, Func<T, bool>? allowNew = null) where T : SyncEntity
        {
            foreach (var incoming in rows)
            {
                if (!existing.ContainsKey(incoming.Id) && incoming is Transaction { InvoiceId: { } changedOnline }
                    && editedHere.Contains(changedOnline))
                {
                    continue; // the document was edited or voided online: its entries stay as they are there
                }

                if (existing.TryGetValue(incoming.Id, out var current))
                {
                    // An entry of a document is only ever changed, and audited, through that document.
                    var record = current is Transaction { InvoiceId: { } document } ? document : current.Id;
                    if (!editedHere.Contains(record) && ApplyDeviceValues(db, current, incoming))
                    {
                        changed.Add(current);
                    }
                }
                else if (allowNew is null || allowNew(incoming))
                {
                    db.Add(incoming);
                    changed.Add(incoming);
                }
            }
        }
    }

    /// <summary>Keep identity, version, audit metadata and server-assigned voucher numbers when retrying.</summary>
    private static bool ApplyDeviceValues<T>(PostgresDbContext db, T current, T incoming) where T : SyncEntity
    {
        var source = db.Entry(incoming).CurrentValues;
        var changed = false;
        foreach (var field in db.Entry(current).Properties)
        {
            var name = field.Metadata.Name;
            if (name is nameof(SyncEntity.Id) or nameof(SyncEntity.CompanyId) or nameof(SyncEntity.Version)
                or nameof(SyncEntity.CreatedAtUtc) or nameof(SyncEntity.CreatedBy) or nameof(SyncEntity.UpdatedAtUtc)
                or nameof(SyncEntity.UpdatedBy) or nameof(SyncEntity.UpdatedOnDevice)
                or nameof(Transaction.VoucherNo) or nameof(Transaction.IsProvisionalNo)
                or nameof(Invoice.Number) or nameof(Invoice.FiscalYear) or nameof(Invoice.Sequence))
            {
                continue;
            }

            if (!Equals(field.CurrentValue, source[name]))
            {
                field.CurrentValue = source[name];
                changed = true;
            }
        }

        return changed;
    }
}
