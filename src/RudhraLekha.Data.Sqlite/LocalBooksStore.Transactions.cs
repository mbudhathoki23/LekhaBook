using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    public async Task<LocalResult<List<TransactionDto>>> GetTransactionsAsync(Guid companyId, IReadOnlySet<TransactionType> visibleTypes, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var allowed = visibleTypes.ToList();
        var txns = await db.PostedTransactions(companyId)
            .Where(t => allowed.Contains(t.Type))
            .OrderByDescending(t => t.Date).ThenByDescending(t => t.CreatedAtUtc)
            .ToListAsync(ct);
        return LocalResult<List<TransactionDto>>.Success(txns.Select(BookDtos.Transaction).ToList());
    }

    public async Task<LocalResult<TransactionDto>> GetTransactionAsync(Guid companyId, Guid transactionId, IReadOnlySet<TransactionType> visibleTypes, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var txn = await db.Transactions.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == transactionId && t.CompanyId == companyId && !t.IsDeleted, ct);
        if (txn is null)
        {
            return LocalResult<TransactionDto>.NotFound();
        }

        return visibleTypes.Contains(txn.Type)
            ? LocalResult<TransactionDto>.Success(BookDtos.Transaction(txn))
            : LocalResult<TransactionDto>.Forbidden("You don't have permission to view this entry.");
    }

    public async Task<LocalResult<TransactionDto>> AddTransactionAsync(
        Guid companyId, CreateTransactionRequest request, Guid userId, bool enqueueOutbox, IReadOnlySet<TransactionType>? visibleTypes = null, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<TransactionDto>.UserChanged();

        return await PostAsync(db, companyId, request, userId, enqueueOutbox, visibleTypes, null, ct);
    }

    private async Task<LocalResult<TransactionDto>> PostAsync(
        SqliteDbContext db, Guid companyId, CreateTransactionRequest request, Guid userId, bool enqueueOutbox,
        IReadOnlySet<TransactionType>? visibleTypes, SyncAdjustmentPayload? adjustment, CancellationToken ct)
    {
        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return LocalResult<TransactionDto>.BadRequest(JoinErrors(errors));
        }

        var type = MasterValidation.ParseTransactionType(request.Type)!.Value;
        var id = request.Id ?? Guid.CreateVersion7();

        if (await db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct) is { } existing)
        {
            return TransactionChanges.CanReplay(existing, companyId, userId)
                ? LocalResult<TransactionDto>.Success(BookDtos.Transaction(existing))
                : LocalResult<TransactionDto>.Conflict("That id is already in use.");
        }

        var today = await CompanyTodayAsync(db, companyId, ct);
        var date = request.Date ?? today;
        if (date > today)
        {
            return LocalResult<TransactionDto>.BadRequest("The date can't be in the future.");
        }

        var now = UtcNow;
        var txn = TransactionChanges.Create(companyId, id, type, date, request);
        StampCreated(txn, now, userId);

        if (await db.PostingErrorsAsync(txn, ct) is { } postingErrors)
        {
            return LocalResult<TransactionDto>.BadRequest(JoinErrors(postingErrors));
        }

        if (request.CheckForDuplicates && await FindDuplicatesAsync(db, txn, visibleTypes, ct) is { Count: > 0 } dups)
        {
            return LocalResult<TransactionDto>.Duplicate(new DuplicateTransactionWarning(dups.Select(BookDtos.Transaction).ToList()));
        }

        db.Transactions.Add(txn);
        if (enqueueOutbox && adjustment is not null)
        {
            OutboxWriter.Add(db, txn, SyncEntityType.Adjustment, SyncOperation.Create,
                adjustment with { Adjustment = adjustment.Adjustment with { Id = id, Date = date } });
        }
        else if (enqueueOutbox)
        {
            OutboxWriter.Add(db, txn, SyncEntityType.Transaction, SyncOperation.Create,
                request with { Id = id, Date = date, CheckForDuplicates = false });
        }

        await db.SaveChangesAsync(ct);
        return LocalResult<TransactionDto>.Success(BookDtos.Transaction(txn), 201);
    }

    public async Task<LocalResult<TransactionDto>> UpdateTransactionAsync(
        Guid companyId, Guid transactionId, UpdateTransactionRequest request, Guid userId, bool enqueueOutbox, IReadOnlySet<TransactionType>? visibleTypes = null, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<TransactionDto>.UserChanged();

        var txn = await db.Transactions.SingleOrDefaultAsync(t => t.Id == transactionId && t.CompanyId == companyId && !t.IsDeleted, ct);
        if (txn is null)
        {
            return LocalResult<TransactionDto>.NotFound("That entry doesn't exist.");
        }

        if (txn.InvoiceId is not null) return LocalResult<TransactionDto>.BadRequest(BelongsToDocument);

        if (txn.Status != TransactionStatus.Posted)
        {
            return LocalResult<TransactionDto>.NotFound("That entry was voided.");
        }

        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return LocalResult<TransactionDto>.BadRequest(JoinErrors(errors));
        }

        if (request.Type is not null && MasterValidation.ParseTransactionType(request.Type) != txn.Type)
        {
            return LocalResult<TransactionDto>.BadRequest("An entry's type can't be changed. Void it and add a new one.");
        }

        var today = await CompanyTodayAsync(db, companyId, ct);
        if (request.Date == default || request.Date > today)
        {
            return LocalResult<TransactionDto>.BadRequest("The date can't be in the future.");
        }

        var checkDuplicates = TransactionChanges.NeedsDuplicateCheck(txn, request);
        var now = UtcNow;
        TransactionChanges.Apply(txn, request);
        txn.UpdatedAtUtc = now;
        txn.UpdatedBy = userId;

        if (await db.PostingErrorsAsync(txn, ct) is { } postingErrors)
        {
            return LocalResult<TransactionDto>.BadRequest(JoinErrors(postingErrors));
        }

        if (checkDuplicates && await FindDuplicatesAsync(db, txn, visibleTypes, ct) is { Count: > 0 } dups)
        {
            return LocalResult<TransactionDto>.Duplicate(new DuplicateTransactionWarning(dups.Select(BookDtos.Transaction).ToList()));
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            var create = new CreateTransactionRequest(
                txn.Type.ToString(), txn.Date, txn.Amount, txn.FromAccountId, txn.ToAccountId,
                txn.Remarks, txn.ChequeNo, txn.ChequeDate, txn.Id);
            var update = new SyncUpdatePayload(transactionId, request with { CheckForDuplicates = false });
            await OutboxWriter.EditAsync(db, txn, SyncEntityType.Transaction, create, update, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<TransactionDto>.Success(BookDtos.Transaction(txn));
    }

    public async Task<LocalResult<bool>> VoidTransactionAsync(Guid companyId, Guid transactionId, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<bool>.UserChanged();

        var txn = await db.Transactions.SingleOrDefaultAsync(t => t.Id == transactionId && t.CompanyId == companyId && !t.IsDeleted, ct);
        if (txn is null)
        {
            return LocalResult<bool>.NotFound("That entry doesn't exist.");
        }

        if (txn.InvoiceId is not null) return LocalResult<bool>.BadRequest(BelongsToDocument);

        if (txn.Status == TransactionStatus.Void)
        {
            return LocalResult<bool>.Success(true, 204);
        }

        var now = UtcNow;
        txn.Status = TransactionStatus.Void;
        txn.UpdatedAtUtc = now;
        txn.UpdatedBy = userId;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            await OutboxWriter.RemoveAsync(db, txn, SyncEntityType.Transaction, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<bool>.Success(true, 204);
    }

    public async Task<(bool IsParty, string ViewPermission)?> AdjustmentTargetAsync(
        Guid companyId, Guid accountId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var target = await db.AdjustmentAccountAsync(companyId, accountId, ct);
        return target is null ? null : (target.Type == AccountType.Party, MasterRules.AdjustmentViewPermission(target));
    }

    public async Task<LocalResult<bool>> AdjustBalanceAsync(Guid companyId, Guid accountId, AdjustBalanceRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<bool>.UserChanged();

        if (await db.AdjustmentAccountAsync(companyId, accountId, ct) is not { } account)
        {
            return LocalResult<bool>.NotFound("That account doesn't exist.");
        }

        if (await db.AdjustmentSystemIdAsync(companyId, ct) is not { } system)
        {
            return LocalResult<bool>.Conflict("This company has no adjustment account.");
        }

        if (request.Id == Guid.Empty) request = request with { Id = Guid.CreateVersion7() };
        var create = TransactionChanges.Adjustment(account, system, request);
        var result = await PostAsync(db, companyId, create, userId, enqueueOutbox, null, new(accountId, request), ct);
        return result.Ok ? LocalResult<bool>.Success(true, 204) : new(false, result.Error, result.StatusCode);
    }

    private static async Task<List<Transaction>> FindDuplicatesAsync(
        SqliteDbContext db, Transaction txn, IReadOnlySet<TransactionType>? visibleTypes, CancellationToken ct)
    {
        if (PostingRules.PartyId(txn.Type, txn.FromAccountId, txn.ToAccountId) is not { } partyId)
        {
            return [];
        }

        var allowed = visibleTypes?.ToArray() ?? Enum.GetValues<TransactionType>();
        return await db.FindDuplicatesAsync(txn, partyId, allowed, ct);
    }
}
