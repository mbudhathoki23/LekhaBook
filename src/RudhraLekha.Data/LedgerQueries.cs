using Microsoft.EntityFrameworkCore;
using RudhraLekha.Domain;

namespace RudhraLekha.Data;

/// <summary>An account statement with the names of the accounts on the other side of each entry.</summary>
public sealed record AccountLedger(Account Account, IReadOnlyList<LedgerLine> Lines, IReadOnlyDictionary<Guid, string> AccountNames)
{
    public decimal ClosingBalance => Lines.Count > 0 ? Lines[^1].Balance : Balances.SignedOpening(Account);

    public string? OtherSide(Transaction t)
    {
        var other = t.ToAccountId == Account.Id ? t.FromAccountId : t.ToAccountId;
        return AccountNames.GetValueOrDefault(other);
    }
}

/// <summary>Statement and usage queries shared by the server (PostgreSQL) and devices (SQLite).</summary>
public static class LedgerQueries
{
    /// <summary>The statement for one live account in the company, or null if there is no such account.</summary>
    public static async Task<AccountLedger?> GetLedgerAsync(
        this RudhraLekhaDbContext db, Guid companyId, Guid accountId, CancellationToken cancellationToken = default)
    {
        var account = await db.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == accountId && a.CompanyId == companyId && !a.IsDeleted, cancellationToken);
        if (account is null)
        {
            return null;
        }

        var transactions = await db.PostedTransactions(companyId)
            .Where(t => t.FromAccountId == accountId || t.ToAccountId == accountId)
            .ToListAsync(cancellationToken);

        var lines = Balances.Ledger(account, transactions);
        var otherIds = transactions.Select(t => t.FromAccountId).Concat(transactions.Select(t => t.ToAccountId)).Distinct().ToList();
        var names = await db.Accounts.AsNoTracking()
            .Where(a => a.CompanyId == companyId && otherIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);

        return new AccountLedger(account, lines, names);
    }

    /// <summary>
    /// One query for all proof on the statement, by the document or else the entry it hangs on. A caller still decides
    /// which lines may show it.
    /// </summary>
    public static async Task<ILookup<Guid, Attachment>> GetLedgerAttachmentsAsync(
        this RudhraLekhaDbContext db, AccountLedger ledger, CancellationToken ct = default)
    {
        var ids = ledger.Lines.Select(l => l.Transaction.InvoiceId ?? l.Transaction.Id).ToList();
        var attachments = ids.Count == 0
            ? []
            : await db.Attachments.AsNoTracking()
                .Where(a => a.CompanyId == ledger.Account.CompanyId && !a.IsDeleted
                    && ((a.TransactionId != null && ids.Contains(a.TransactionId.Value))
                        || (a.InvoiceId != null && ids.Contains(a.InvoiceId.Value))))
                .OrderBy(a => a.CreatedAtUtc).ThenBy(a => a.Id)
                .ToListAsync(ct);
        return attachments.ToLookup(a => (a.InvoiceId ?? a.TransactionId)!.Value);
    }

    /// <summary>Whether any entry or document that isn't deleted (posted or void) uses the account.</summary>
    public static async Task<bool> IsAccountInUseAsync(
        this RudhraLekhaDbContext db, Guid companyId, Guid accountId, CancellationToken cancellationToken = default) =>
        await db.Transactions.AnyAsync(
            t => t.CompanyId == companyId && !t.IsDeleted && (t.FromAccountId == accountId || t.ToAccountId == accountId),
            cancellationToken)
        || await db.Invoices.AnyAsync(i => i.CompanyId == companyId && !i.IsDeleted && i.PartyId == accountId, cancellationToken);
}
