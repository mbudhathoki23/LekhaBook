using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    public async Task<LocalResult<List<MoneyAccountDto>>> GetMoneyAccountsAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var accounts = await db.MoneyAccounts(companyId).AsNoTracking().ToListAsync(ct);
        var balances = await db.GetBalancesAsync(companyId, ct);
        return LocalResult<List<MoneyAccountDto>>.Success(BookDtos.MoneyAccounts(accounts, balances));
    }

    public async Task<LocalResult<MoneyAccountDto>> GetMoneyAccountAsync(Guid companyId, Guid accountId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var account = await db.MoneyAccounts(companyId).AsNoTracking().SingleOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null)
        {
            return LocalResult<MoneyAccountDto>.NotFound();
        }

        return LocalResult<MoneyAccountDto>.Success(BookDtos.MoneyAccount(account, await db.GetBalanceAsync(account, ct)));
    }

    public async Task<LocalResult<MoneyAccountDto>> AddMoneyAccountAsync(Guid companyId, SaveMoneyAccountRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        if (MasterValidation.Validate(request, isNew: true) is { Count: > 0 } errors)
        {
            return LocalResult<MoneyAccountDto>.BadRequest(JoinErrors(errors));
        }

        var id = request.Id ?? Guid.CreateVersion7();
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<MoneyAccountDto>.UserChanged();

        if (await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) is { } existing)
        {
            return existing.CompanyId == companyId && existing.IsMoneyAccount && !existing.IsDeleted
                ? LocalResult<MoneyAccountDto>.Success(BookDtos.MoneyAccount(existing, await db.GetBalanceAsync(existing, ct)))
                : LocalResult<MoneyAccountDto>.Conflict("That id is already in use.");
        }

        var today = await CompanyTodayAsync(db, companyId, ct);
        var asOf = request.OpeningAsOf ?? today;
        var type = MasterValidation.ParseMoneyType(request.Type)!.Value;
        var now = UtcNow;
        var account = new Account { Id = id, CompanyId = companyId, Name = request.Name };
        AccountChanges.ApplyMoneyAccount(account, request, type, asOf);
        StampCreated(account, now, userId);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Accounts.Add(account);
        if (enqueueOutbox)
        {
            OutboxWriter.Add(db, account, SyncEntityType.MoneyAccount, SyncOperation.Create,
                request with { Id = id, OpeningAsOf = asOf });
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<MoneyAccountDto>.Success(BookDtos.MoneyAccount(account, Balances.SignedOpening(account)), 201);
    }

    public async Task<LocalResult<MoneyAccountDto>> UpdateMoneyAccountAsync(Guid companyId, Guid accountId, SaveMoneyAccountRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        if (MasterValidation.Validate(request, isNew: false) is { Count: > 0 } errors)
        {
            return LocalResult<MoneyAccountDto>.BadRequest(JoinErrors(errors));
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<MoneyAccountDto>.UserChanged();

        var account = await db.MoneyAccounts(companyId).SingleOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null)
        {
            return LocalResult<MoneyAccountDto>.NotFound();
        }

        var type = MasterValidation.ParseMoneyType(request.Type)!.Value;
        if (!AccountChanges.CanChangeType(account, type))
        {
            return LocalResult<MoneyAccountDto>.BadRequest("This account's type can't be changed.");
        }

        var today = await CompanyTodayAsync(db, companyId, ct);
        var amountChanged = Balances.SignedOpening(account) != request.OpeningBalance;
        var (asOf, _) = MasterRules.ResolveOpening(account.OpeningAsOf, request.OpeningAsOf, amountChanged, today);
        var now = UtcNow;
        AccountChanges.ApplyMoneyAccount(account, request, type, asOf);
        account.UpdatedAtUtc = now;
        account.UpdatedBy = userId;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            var effective = request with { Id = accountId, OpeningAsOf = asOf };
            await OutboxWriter.EditAsync(db, account, SyncEntityType.MoneyAccount, effective,
                new SyncMoneyAccountUpdatePayload(accountId, effective), ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<MoneyAccountDto>.Success(BookDtos.MoneyAccount(account, await db.GetBalanceAsync(account, ct)));
    }

    public async Task<LocalResult<bool>> DeleteMoneyAccountAsync(Guid companyId, Guid accountId, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<bool>.UserChanged();

        var account = await db.MoneyAccounts(companyId).SingleOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null)
        {
            return LocalResult<bool>.NotFound();
        }

        if (MasterRules.CheckDeleteMoneyAccount(account, await db.IsUsedByTransactionsAsync(companyId, accountId, ct)) is { } blocked)
        {
            return LocalResult<bool>.Conflict(blocked);
        }

        var now = UtcNow;
        account.IsDeleted = true;
        account.UpdatedAtUtc = now;
        account.UpdatedBy = userId;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            await OutboxWriter.RemoveAsync(db, account, SyncEntityType.MoneyAccount, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<bool>.Success(true, 204);
    }

    public async Task<LocalResult<LedgerDto>> GetAccountLedgerAsync(Guid companyId, Guid accountId, IReadOnlySet<TransactionType> visibleTxnTypes, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ledger = await db.GetLedgerAsync(companyId, accountId, ct);
        if (ledger is null || !ledger.Account.IsMoneyAccount)
        {
            return LocalResult<LedgerDto>.NotFound();
        }

        return LocalResult<LedgerDto>.Success(await BuildLedgerDtoAsync(db, ledger, visibleTxnTypes, ct));
    }

    // ---------------- Income / Expense heads ----------------

    public async Task<LocalResult<List<CategoryDto>>> GetCategoriesAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var heads = await db.ActiveCategoriesAsync(companyId, ct);
        return LocalResult<List<CategoryDto>>.Success(heads.Select(BookDtos.Category).ToList());
    }

    public async Task<LocalResult<CategoryDto>> AddCategoryAsync(Guid companyId, SaveCategoryRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return LocalResult<CategoryDto>.BadRequest(JoinErrors(errors));
        }

        var name = request.Name.Trim();
        var headType = MasterValidation.ParseCategoryType(request.Type)!.Value;
        var id = request.Id == Guid.Empty ? Guid.CreateVersion7() : request.Id;
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<CategoryDto>.UserChanged();

        if (await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) is { } existing)
        {
            return existing.CompanyId == companyId && existing.Type == headType && !existing.IsDeleted
                ? LocalResult<CategoryDto>.Success(BookDtos.Category(existing))
                : LocalResult<CategoryDto>.Conflict("That id is already in use.");
        }

        if (await db.CategoryNameInUseAsync(companyId, headType, name, ct))
        {
            return LocalResult<CategoryDto>.Conflict("There is already a category with that name.");
        }

        var now = UtcNow;
        var account = new Account
        {
            Id = id,
            CompanyId = companyId,
            Name = name,
            Type = headType,
        };
        StampCreated(account, now, userId);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Accounts.Add(account);
        if (enqueueOutbox)
        {
            OutboxWriter.Add(db, account, SyncEntityType.Category, SyncOperation.Create,
                new SaveCategoryRequest(name, headType.ToString(), id));
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<CategoryDto>.Success(BookDtos.Category(account), 201);
    }
}
