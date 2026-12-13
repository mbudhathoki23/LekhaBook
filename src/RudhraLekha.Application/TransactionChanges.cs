using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>Entry construction and editing shared by online saves, sync pushes and the local store.</summary>
public static class TransactionChanges
{
    /// <summary>An idempotency key belongs to the user and company that first saved the entry.</summary>
    public static bool CanReplay(Transaction saved, Guid companyId, Guid userId) =>
        saved.CompanyId == companyId && !saved.IsDeleted && saved.CreatedBy == userId;

    public static Transaction Create(
        Guid companyId, Guid id, TransactionType type, DateOnly date, CreateTransactionRequest request) =>
        new()
        {
            Id = id,
            CompanyId = companyId,
            Type = type,
            VoucherNo = id.ToString(),
            IsProvisionalNo = true,
            Date = date,
            Amount = request.Amount,
            FromAccountId = request.FromAccountId,
            ToAccountId = request.ToAccountId,
            Remarks = MasterValidation.Clean(request.Remarks),
            ChequeNo = MasterValidation.Clean(request.ChequeNo),
            ChequeDate = request.ChequeDate,
        };

    /// <summary>Only recheck a possible duplicate when the matching fields have changed. Call before Apply.</summary>
    public static bool NeedsDuplicateCheck(Transaction entry, UpdateTransactionRequest request) =>
        request.CheckForDuplicates
        && (entry.Date != request.Date || entry.Amount != request.Amount
            || PostingRules.PartyId(entry.Type, entry.FromAccountId, entry.ToAccountId)
                != PostingRules.PartyId(entry.Type, request.FromAccountId, request.ToAccountId));

    public static void Apply(Transaction entry, UpdateTransactionRequest request)
    {
        entry.Date = request.Date;
        entry.Amount = request.Amount;
        entry.FromAccountId = request.FromAccountId;
        entry.ToAccountId = request.ToAccountId;
        entry.Remarks = MasterValidation.Clean(request.Remarks);
        entry.ChequeNo = MasterValidation.Clean(request.ChequeNo);
        entry.ChequeDate = request.ChequeDate;
    }

    public static CreateTransactionRequest Adjustment(Account account, Guid adjustmentId, AdjustBalanceRequest request)
    {
        var type = PostingRules.AdjustmentType(account.Type == AccountType.Party, request.Increase);
        // The debited side receives the increase.
        var (from, to) = request.Increase ? (adjustmentId, account.Id) : (account.Id, adjustmentId);
        return new(type.ToString(), request.Date, request.Amount, from, to, request.Remarks, Id: request.Id);
    }
}
