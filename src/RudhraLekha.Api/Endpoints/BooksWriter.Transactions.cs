using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

internal sealed partial class BooksWriter
{
    private const string ChangedElsewhere = "This entry was changed elsewhere since you opened it.";

    public Task<WriteResult> CreateTransactionAsync(CreateTransactionRequest request) =>
        WriteAsync(() => PrepareTransactionAsync(request));

    private async Task<WriteResult> PrepareTransactionAsync(CreateTransactionRequest request)
    {
        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        var type = MasterValidation.ParseTransactionType(request.Type)!.Value;

        // A retried create (same client-generated id) returns what the first attempt saved.
        if (request.Id is { } requestedId && await FindTransactionByIdAsync(requestedId) is { } existing)
        {
            return Replay(existing);
        }

        var (_, today) = await TodayAsync();
        var date = request.Date ?? today;
        if (date > today)
        {
            return WriteResult.Invalid("date", "The date can't be in the future.");
        }

        if (EntryRules.CheckCreate(member, type, date, today) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        var id = request.Id ?? Guid.CreateVersion7();
        var transaction = TransactionChanges.Create(companyId, id, type, date, request);
        if (await db.PostingErrorsAsync(transaction) is { } postingErrors)
        {
            return WriteResult.Invalid(postingErrors);
        }

        if (await CheckDuplicatesAsync(transaction, request.CheckForDuplicates) is { } duplicate)
        {
            return duplicate;
        }

        db.Transactions.Add(transaction);
        Audit(transaction, "Create", before: null);
        return new WriteResult(WriteStatus.Created, transaction);
    }

    public Task<WriteResult> UpdateTransactionAsync(Guid transactionId, UpdateTransactionRequest request, long? expectedVersion) => WriteAsync(async () =>
    {
        var transaction = await FindTransactionAsync(transactionId);
        if (transaction is null)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That entry doesn't exist.");
        }

        if (transaction.InvoiceId is not null)
        {
            return WriteResult.Invalid("transaction", BelongsToDocument);
        }

        if (transaction.Status != TransactionStatus.Posted)
        {
            return expectedVersion is null
                ? new WriteResult(WriteStatus.NotFound, Error: "That entry was voided.")
                : WriteResult.Conflict("This entry was voided elsewhere.");
        }

        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        if (request.Type is not null && MasterValidation.ParseTransactionType(request.Type) != transaction.Type)
        {
            return WriteResult.Invalid("type", "An entry's type can't be changed. Void it and add a new one.");
        }

        // A device that never got the reply sends the same change again.
        if (expectedVersion is not null && Matches(transaction, request))
        {
            return new WriteResult(WriteStatus.Replayed, transaction);
        }

        var (zone, today) = await TodayAsync();
        if (request.Date == default)
        {
            return WriteResult.Invalid("date", "A date is required.");
        }

        if (request.Date > today)
        {
            return WriteResult.Invalid("date", "The date can't be in the future.");
        }

        if (EntryRules.CheckChange(member, transaction, EntryAction.Edit, request.Date, today, zone) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        var basedOn = transaction.Version;
        if (expectedVersion is { } expected && expected != basedOn)
        {
            return WriteResult.Conflict(ChangedElsewhere);
        }

        var before = Snapshot(transaction);
        var checkDuplicates = TransactionChanges.NeedsDuplicateCheck(transaction, request);
        TransactionChanges.Apply(transaction, request);
        if (await db.PostingErrorsAsync(transaction) is { } postingErrors)
        {
            return WriteResult.Invalid(postingErrors);
        }

        if (await CheckDuplicatesAsync(transaction, checkDuplicates) is { } duplicate)
        {
            return duplicate;
        }

        Audit(transaction, "Update", before);
        return new WriteResult(WriteStatus.Saved, transaction);
    });

    /// <summary>"Delete" voids: the row is kept, and balances and statements skip it (D15).</summary>
    public Task<WriteResult> VoidTransactionAsync(Guid transactionId, long? expectedVersion) => WriteAsync(async () =>
    {
        var transaction = await FindTransactionAsync(transactionId);
        if (transaction is null)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That entry doesn't exist.");
        }

        if (transaction.InvoiceId is not null)
        {
            return WriteResult.Invalid("transaction", BelongsToDocument);
        }

        var alreadyVoid = transaction.Status == TransactionStatus.Void;
        if (alreadyVoid && member.Has(EntryRules.PermissionFor(transaction.Type, EntryAction.Delete)))
        {
            return new WriteResult(WriteStatus.Replayed, transaction); // a retried void
        }

        var (zone, today) = await TodayAsync();
        if (EntryRules.CheckChange(member, transaction, EntryAction.Delete, null, today, zone) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        var basedOn = transaction.Version;
        if (expectedVersion is { } expected && expected != basedOn)
        {
            return WriteResult.Conflict(ChangedElsewhere);
        }

        var before = Snapshot(transaction);
        transaction.Status = TransactionStatus.Void;
        Audit(transaction, "Void", before);
        return new WriteResult(WriteStatus.Saved, transaction);
    });

    public Task<WriteResult> CreateAdjustmentAsync(Guid accountId, AdjustBalanceRequest request) => WriteAsync(async () =>
    {
        if (await db.AdjustmentAccountAsync(companyId, accountId) is not { } account)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That account doesn't exist.");
        }

        if (!member.Has(MasterRules.AdjustmentViewPermission(account)))
        {
            return WriteResult.Forbidden("You don't have permission to view this account.");
        }

        if (await db.AdjustmentSystemIdAsync(companyId) is not { } adjustment)
        {
            return WriteResult.Conflict("This company has no adjustment account.");
        }

        return await PrepareTransactionAsync(TransactionChanges.Adjustment(account, adjustment, request));
    });

    private async Task<WriteResult?> CheckDuplicatesAsync(Transaction transaction, bool checkDuplicates)
    {
        var party = checkDuplicates ? PostingRules.PartyId(transaction.Type, transaction.FromAccountId, transaction.ToAccountId) : null;
        if (party is not { } partyId)
        {
            return null;
        }

        var visible = Enum.GetValues<TransactionType>()
            .Where(t => PostingRules.PartyId(t, Guid.Empty, Guid.Empty) is not null && member.Has(EntryRules.ViewPermissionFor(t)))
            .ToArray();
        var matches = await db.FindDuplicatesAsync(transaction, partyId, visible);
        return matches.Count == 0 ? null : new WriteResult(WriteStatus.PossibleDuplicate, Duplicates: matches);
    }

    private Task<Transaction?> FindTransactionAsync(Guid id) =>
        db.Transactions.SingleOrDefaultAsync(t => t.Id == id && t.CompanyId == companyId && !t.IsDeleted);

    /// <summary>By id across companies: only to tell a retry from an id that is already taken.</summary>
    private Task<Transaction?> FindTransactionByIdAsync(Guid id) =>
        db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id);

    private WriteResult Replay(Transaction existing) =>
        !TransactionChanges.CanReplay(existing, companyId, member.UserId)
            ? WriteResult.Conflict("That id is already in use.")
            : new WriteResult(WriteStatus.Replayed, existing);

    private static bool Matches(Transaction t, UpdateTransactionRequest r) =>
        t.Date == r.Date && t.Amount == r.Amount && t.FromAccountId == r.FromAccountId && t.ToAccountId == r.ToAccountId
        && t.Remarks == MasterValidation.Clean(r.Remarks) && t.ChequeNo == MasterValidation.Clean(r.ChequeNo)
        && t.ChequeDate == r.ChequeDate;
}
