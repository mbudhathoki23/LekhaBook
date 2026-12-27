using Microsoft.EntityFrameworkCore;
using RudhraLekha.Domain;

namespace RudhraLekha.Data;

/// <summary>Account and posting queries shared by the device and the API. Keep the predicates SQL-translatable.</summary>
public static class BookQueries
{
    public static IQueryable<Account> MoneyAccounts(this RudhraLekhaDbContext db, Guid companyId, bool includeDeleted = false)
    {
        var accounts = db.Accounts.Where(a => a.CompanyId == companyId
            && (a.Type == AccountType.Cash || a.Type == AccountType.Bank || a.Type == AccountType.Cheque || a.Type == AccountType.Wallet));
        return includeDeleted ? accounts : accounts.Where(a => !a.IsDeleted);
    }

    /// <summary>
    /// Income and expense heads by name. Includes the built-in Sales and Purchases accounts, whose names reports need;
    /// <see cref="PostingErrorsAsync"/> keeps entries off them.
    /// </summary>
    public static Task<List<Account>> ActiveCategoriesAsync(
        this RudhraLekhaDbContext db, Guid companyId, CancellationToken ct = default) =>
        db.Accounts.AsNoTracking()
            .Where(a => a.CompanyId == companyId && !a.IsDeleted && a.IsActive
                && (a.Type == AccountType.Income || a.Type == AccountType.Expense))
            .OrderBy(a => a.Name)
            .ToListAsync(ct);

    public static async Task<bool> CategoryNameInUseAsync(
        this RudhraLekhaDbContext db, Guid companyId, AccountType type, string name, CancellationToken ct = default)
    {
        var names = await db.Accounts.AsNoTracking()
            .Where(a => a.CompanyId == companyId && !a.IsDeleted && a.Type == type)
            .Select(a => a.Name)
            .ToListAsync(ct);
        return names.Contains(name, StringComparer.CurrentCultureIgnoreCase);
    }

    /// <summary>
    /// Why a new category can't have this name, or null when it can. A built-in account isn't offered for entries, so
    /// "already a category" would send the user looking for one they can't see (D53).
    /// </summary>
    public static async Task<string?> CategoryNameErrorAsync(
        this RudhraLekhaDbContext db, Guid companyId, AccountType type, string name, CancellationToken ct = default)
    {
        var accounts = await db.Accounts.AsNoTracking()
            .Where(a => a.CompanyId == companyId && !a.IsDeleted && a.Type == type)
            .Select(a => new { a.Name, a.Role })
            .ToListAsync(ct);
        var taken = accounts.Where(a => string.Equals(a.Name, name, StringComparison.CurrentCultureIgnoreCase)).ToList();
        if (taken.Count == 0) return null;
        return taken.All(a => a.Role is not null)
            ? $"\"{taken[0].Name}\" is kept for sales and purchase documents. Choose another name."
            : "There is already a category with that name.";
    }

    public static async Task<Account?> AdjustmentAccountAsync(
        this RudhraLekhaDbContext db, Guid companyId, Guid accountId, CancellationToken ct = default)
    {
        var account = await db.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == accountId && a.CompanyId == companyId && !a.IsDeleted, ct);
        return account is { Type: AccountType.Party } or { IsMoneyAccount: true } ? account : null;
    }

    public static Task<Guid?> AdjustmentSystemIdAsync(
        this RudhraLekhaDbContext db, Guid companyId, CancellationToken ct = default) =>
        db.Accounts.Where(a => a.CompanyId == companyId && !a.IsDeleted && a.Type == AccountType.System)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public static Task<List<Account>> GetPartiesAsync(
        this RudhraLekhaDbContext db, Guid companyId, IReadOnlyCollection<PartyType> visible, CancellationToken ct = default)
    {
        var types = visible.ToArray();
        return db.Accounts.AsNoTracking()
            .Where(a => a.CompanyId == companyId && !a.IsDeleted && a.Type == AccountType.Party && a.PartyType != null
                && types.Contains(a.PartyType.Value))
            .OrderBy(a => a.Name)
            .ToListAsync(ct);
    }

    public static Task<Dictionary<Guid, string>> CategoryNamesAsync(
        this RudhraLekhaDbContext db, Guid companyId, CancellationToken ct = default) =>
        db.PartyCategories.AsNoTracking()
            .Where(c => c.CompanyId == companyId)
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

    public static async Task<string?> PartyCategoryNameAsync(
        this RudhraLekhaDbContext db, Account party, CancellationToken ct = default) =>
        party.PartyCategoryId is { } id
            ? await db.PartyCategories.AsNoTracking()
                .Where(c => c.CompanyId == party.CompanyId && c.Id == id)
                .Select(c => c.Name)
                .SingleOrDefaultAsync(ct)
            : null;

    public static Task<bool> HasPartyCategoryAsync(
        this RudhraLekhaDbContext db, Guid companyId, Guid categoryId, CancellationToken ct = default) =>
        db.PartyCategories.AnyAsync(c => c.Id == categoryId && c.CompanyId == companyId && !c.IsDeleted, ct);

    /// <summary>Read-only entries that affect balances. Voids still count separately when checking account deletion.</summary>
    public static IQueryable<Transaction> PostedTransactions(this RudhraLekhaDbContext db, Guid companyId) =>
        db.Transactions.AsNoTracking()
            .Where(t => t.CompanyId == companyId && !t.IsDeleted && t.Status == TransactionStatus.Posted);

    /// <summary>
    /// Checks an entry made by hand. Both accounts must exist in this company, and neither may be a built-in one that only
    /// documents post to, or the registers would no longer equal their ledgers (D53, D58). That last rule isn't in
    /// <see cref="PostingRules.Validate"/> because backups and upgrades may hold entries saved before it.
    /// Report the same field first on either provider.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string[]>?> PostingErrorsAsync(
        this RudhraLekhaDbContext db, Transaction transaction, CancellationToken ct = default)
    {
        var ids = new[] { transaction.FromAccountId, transaction.ToAccountId };
        var accounts = await db.Accounts.AsNoTracking()
            .Where(a => a.CompanyId == transaction.CompanyId && !a.IsDeleted && ids.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);
        if (!accounts.TryGetValue(transaction.FromAccountId, out var from))
        {
            return new Dictionary<string, string[]> { ["fromAccountId"] = ["That account doesn't exist."] };
        }

        if (!accounts.TryGetValue(transaction.ToAccountId, out var to))
        {
            return new Dictionary<string, string[]> { ["toAccountId"] = ["That account doesn't exist."] };
        }

        if (from.Role is not null || to.Role is not null)
        {
            return new Dictionary<string, string[]>
            {
                [from.Role is not null ? "fromAccountId" : "toAccountId"] = ["Only sales and purchase documents use that account. Choose another category."],
            };
        }

        var errors = PostingRules.Validate(transaction, from, to);
        return errors.Count == 0 ? null : new Dictionary<string, string[]> { ["transaction"] = [.. errors] };
    }

    /// <summary>
    /// The caller supplies the types it may show, and on the server holds the company version lock. Documents are left
    /// out: a payment on the day of a sale for the same amount is not a repeat (D53).
    /// </summary>
    public static Task<List<Transaction>> FindDuplicatesAsync(
        this RudhraLekhaDbContext db, Transaction transaction, Guid partyId, TransactionType[] visible, CancellationToken ct = default) =>
        db.PostedTransactions(transaction.CompanyId)
            .Where(t => t.Id != transaction.Id && t.InvoiceId == null && t.Date == transaction.Date && t.Amount == transaction.Amount
                && (t.FromAccountId == partyId || t.ToAccountId == partyId) && visible.Contains(t.Type))
            .OrderByDescending(t => t.CreatedAtUtc).ThenBy(t => t.Id)
            .ToListAsync(ct);
}
