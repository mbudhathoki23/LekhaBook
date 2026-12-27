using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>DTOs shared by REST and the offline store. Balances and visibility come from the caller.</summary>
public static class BookDtos
{
    public static List<PartyDto> Parties(
        IEnumerable<Account> parties, IReadOnlyDictionary<Guid, decimal> balances, IReadOnlyDictionary<Guid, string> categories) =>
        parties.Select(p => Party(p, balances.GetValueOrDefault(p.Id),
            p.PartyCategoryId is { } id ? categories.GetValueOrDefault(id) : null)).ToList();

    public static PartyDto Party(Account party, decimal balance, string? categoryName) =>
        new(party.Id, party.Name, party.PartyType!.Value.ToString(), party.Phone, party.Email, party.Address, party.Pan,
            categoryName is null ? null : party.PartyCategoryId, categoryName,
            party.OpeningBalance, MasterValidation.OpeningSideName(party.OpeningSide),
            party.OpeningAsOf, balance, party.CreatedAtUtc);

    public static List<MoneyAccountDto> MoneyAccounts(IEnumerable<Account> accounts, IReadOnlyDictionary<Guid, decimal> balances) =>
        accounts.OrderBy(a => MoneyTypeOrder(a.Type)).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(a => MoneyAccount(a, balances.GetValueOrDefault(a.Id)))
            .ToList();

    private static int MoneyTypeOrder(AccountType type) => type switch
    {
        AccountType.Cash => 0,
        AccountType.Bank => 1,
        AccountType.Wallet => 2,
        _ => 3,
    };

    public static MoneyAccountDto MoneyAccount(Account account, decimal balance) =>
        new(account.Id, account.Name, account.Type.ToString(), account.AccountHolderName, account.AccountNumber,
            Balances.SignedOpening(account), account.OpeningAsOf, account.IsSystem, balance);

    public static TransactionDto Transaction(Transaction entry) =>
        new(entry.Id, entry.CompanyId, entry.Type.ToString(), entry.VoucherNo, entry.Date, entry.Amount,
            entry.FromAccountId, entry.ToAccountId, entry.Remarks, entry.ChequeNo, entry.ChequeDate,
            entry.Status.ToString(), entry.CreatedBy ?? Guid.Empty, entry.CreatedAtUtc, entry.InvoiceId);

    public static CategoryDto Category(Account account) => new(account.Id, account.Name, account.Type.ToString(), account.Role is not null);

    public static AttachmentDto Attachment(Attachment file) =>
        new(file.Id, file.TransactionId, file.AccountId, file.FileName, file.ContentType, file.SizeBytes, file.StorageKey, file.CreatedAtUtc, file.InvoiceId);

    /// <summary>Every posted line contributes to the balance. Proof is shown only for permitted entry types.</summary>
    public static List<LedgerLineDto> LedgerLines(
        IEnumerable<LedgerLine> lines, Func<Transaction, string?> otherSide,
        ILookup<Guid, Attachment> attachments, Func<TransactionType, bool> canView)
    {
        return lines.Select(line =>
        {
            var entry = line.Transaction;
            return new LedgerLineDto(
                entry.Id, entry.Type.ToString(), entry.VoucherNo, entry.Date, line.Debit, line.Credit, line.Balance,
                otherSide(entry), entry.Remarks, entry.ChequeNo,
                canView(entry.Type) ? attachments[entry.InvoiceId ?? entry.Id].Select(Attachment).ToList() : [], entry.InvoiceId);
        }).ToList();
    }
}
