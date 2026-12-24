using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Postgres;

/// <summary>
/// Server change numbers (AGENT_PLAN § 6.2). Every written row gets its own version from the company's
/// counter row. The UPDATE locks that row until the surrounding transaction commits, so writes to one
/// company are serialized and a version can never become visible before a lower one.
/// </summary>
public static class CompanyVersions
{
    /// <summary>Stage the first version sequence and its counter before the new company becomes visible.</summary>
    public static void AddCompanyBooks(this PostgresDbContext db, CompanyBooks books)
    {
        var company = books.Company;
        long version = 0;
        foreach (var row in books.Categories.Cast<SyncEntity>().Concat(books.Accounts).Concat(books.Products).Concat(books.Invoices).Concat(books.Transactions))
        {
            row.Version = ++version;
        }

        company.Version = ++version;
        db.Companies.Add(company);
        db.PartyCategories.AddRange(books.Categories);
        db.Accounts.AddRange(books.Accounts);
        db.Products.AddRange(books.Products);
        db.Invoices.AddRange(books.Invoices);
        db.Transactions.AddRange(books.Transactions);
        db.CompanySyncStates.Add(new CompanySyncState { CompanyId = company.Id, LastVersion = version });
    }

    /// <summary>
    /// Stamps <paramref name="rows"/> with consecutive new versions and the server's time and user, then saves
    /// everything in one transaction. New rows also get their created fields. <paramref name="stillValid"/> runs once
    /// the counter row is locked (so no other write to the company can slip in); if it returns false nothing is saved.
    /// </summary>
    /// <returns>False if <paramref name="stillValid"/> refused.</returns>
    public static Task<bool> SaveWithVersionsAsync(
        this PostgresDbContext db, Guid companyId, IReadOnlyList<SyncEntity> rows, Guid userId, DateTime nowUtc,
        Func<Task<bool>>? stillValid = null, CancellationToken cancellationToken = default) =>
        CommitAsync<bool>(db, companyId, rows.Count, userId, nowUtc, async () =>
            stillValid is null || await stillValid() ? (true, rows) : (false, null), cancellationToken);

    /// <summary>
    /// Reserve one version before reading the accounts or entry a write depends on. Preparing a rejected change
    /// or replay returns no rows, so the counter, audit records and book changes all roll back together.
    /// </summary>
    public static Task<TResult> WriteWithVersionAsync<TResult>(
        this PostgresDbContext db, Guid companyId, Guid userId, DateTime nowUtc,
        Func<Task<TResult>> prepare, Func<TResult, IReadOnlyList<SyncEntity>?> changedRows, CancellationToken cancellationToken = default) =>
        CommitAsync<TResult>(db, companyId, 1, userId, nowUtc, async () =>
        {
            var result = await prepare();
            return (result, changedRows(result));
        }, cancellationToken);

    /// <summary>
    /// A migration retry only knows which rows need versions after reading the records and audit log
    /// under the company lock. A null result rejects the merge. An empty result is a successful replay.
    /// </summary>
    public static Task<bool> MergeWithVersionsAsync(
        this PostgresDbContext db, Guid companyId, Guid userId, DateTime nowUtc,
        Func<Task<IReadOnlyList<SyncEntity>?>> prepare, CancellationToken cancellationToken = default) =>
        CommitAsync<bool>(db, companyId, 1, userId, nowUtc, async () =>
        {
            var rows = await prepare();
            return (rows is not null, rows is { Count: > 0 } ? rows : null);
        }, cancellationToken);

    private static async Task<TResult> CommitAsync<TResult>(
        PostgresDbContext db, Guid companyId, int count, Guid userId, DateTime nowUtc,
        Func<Task<(TResult Result, IReadOnlyList<SyncEntity>? Rows)>> prepare, CancellationToken cancellationToken)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var last = await ClaimAsync(db, companyId, count, cancellationToken);
        var (result, rows) = await prepare();
        if (rows is null)
        {
            return result;
        }

        var next = last - count + 1;
        if (rows.Count > count)
        {
            // The first claim already holds the lock. Extend the range without consuming a gap.
            await IncrementAsync(db, companyId, rows.Count - count, cancellationToken);
        }

        foreach (var row in rows)
        {
            if (db.Entry(row).State == EntityState.Added)
            {
                row.CreatedAtUtc = nowUtc;
                row.CreatedBy = userId;
            }

            row.Version = next++;
            row.UpdatedAtUtc = nowUtc;
            row.UpdatedBy = userId;
            row.UpdatedOnDevice = null; // written through the API, not by a device's sync
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>Reserves <paramref name="count"/> versions and returns the highest one. Must run inside a transaction.</summary>
    private static async Task<long> ClaimAsync(PostgresDbContext db, Guid companyId, int count, CancellationToken cancellationToken)
    {
        await IncrementAsync(db, companyId, count, cancellationToken);
        return await db.CompanySyncStates
            .Where(s => s.CompanyId == companyId)
            .Select(s => s.LastVersion)
            .SingleAsync(cancellationToken);
    }

    private static async Task IncrementAsync(PostgresDbContext db, Guid companyId, int count, CancellationToken ct)
    {
        var updated = await db.CompanySyncStates
            .Where(s => s.CompanyId == companyId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastVersion, x => x.LastVersion + count), ct);
        if (updated != 1)
        {
            throw new InvalidOperationException($"Company {companyId} has no sync state row.");
        }
    }
}
