using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Client;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

internal static class LocalResults
{
    public static ApiResult<T> ToApi<T>(this LocalResult<T> result) =>
        new(result.Value, result.Error, result.StatusCode) { DuplicateWarning = result.DuplicateWarning };

    public static ApiResult<T> AfterWrite<T>(this LocalResult<T> result, ISyncService sync, bool queued)
    {
        if (result.Ok && queued) sync.NotifyLocalWrite();
        return result.ToApi();
    }
}

/// <summary>Keep the same author and storage mode across an asynchronous permission check and the write.</summary>
internal sealed class DeviceWrites(ISessionService session, ISyncService sync)
{
    public Task<ApiResult<T>> SaveAsync<T>(string? denied, Func<Guid, bool, Task<LocalResult<T>>> write) =>
        SaveAsync(() => Task.FromResult(denied), write);

    public async Task<ApiResult<T>> SaveAsync<T>(Func<Task<string?>> check, Func<Guid, bool, Task<LocalResult<T>>> write)
    {
        var userId = session.Me?.UserId;
        var local = session.IsLocalMode;
        if (await check() is { } denied) return new(default, denied, 403);
        if (userId != session.Me?.UserId || local != session.IsLocalMode || session.IsLocked || (!local && userId is null))
        {
            return new(default, "The active user has changed.", 403);
        }

        var saved = await write(userId ?? UserDatabaseFactory.LocalOfflineUserId, !local);
        return saved.AfterWrite(sync, !local && userId == session.Me?.UserId);
    }
}

/// <summary>Bridges Offline Local Mode (no online account) into SessionService.</summary>
public sealed class DeviceLocalSessionProvider(LocalBooksStore store, UserDatabaseFactory databases) : ILocalSessionProvider
{
    public Guid LocalUserId => UserDatabaseFactory.LocalOfflineUserId;

    public async Task<bool> HasCompaniesAsync()
    {
        if (!databases.DatabaseExists(LocalUserId))
        {
            return false; // don't create one just to look
        }

        await using var db = databases.CreateDbContextForUser(LocalUserId);
        return await db.Companies.AnyAsync(company => !company.IsDeleted);
    }

    public async Task<bool> HasSavedCompanyAsync(Guid companyId)
    {
        if (!databases.DatabaseExists(LocalUserId))
        {
            return false;
        }

        await using var db = databases.CreateDbContextForUser(LocalUserId);
        return await db.Companies.AnyAsync(company => company.Id == companyId);
    }

    public async Task<IReadOnlyList<CompanySummary>> ListCompaniesAsync() => await store.ListCompaniesAsync();
}

/// <summary>
/// Provides the MAUI screens with SQLite data and queues authorized changes while the device is offline.
/// </summary>
public sealed class SqliteDataService(
    LocalBooksStore store,
    ISessionService session,
    ISyncService sync,
    TimeProvider? clock = null) : IDataService
{
    private readonly DeviceRules _rules = new(session, store, clock ?? TimeProvider.System);

    private static ApiResult<T> Refused<T>(string why) => new(default, why, 403);

    private const string NoAccounts = "You don't have permission to view accounts.";

    private readonly DeviceWrites _writes = new(session, sync);

    public async Task<ApiResult<List<PartyDto>>> GetPartiesAsync(Guid companyId) =>
        (await store.GetPartiesAsync(companyId, _rules.VisiblePartyTypes(companyId))).ToApi();

    public async Task<ApiResult<PartyDto>> GetPartyAsync(Guid companyId, Guid partyId) =>
        (await store.GetPartyAsync(companyId, partyId, _rules.VisiblePartyTypes(companyId))).ToApi();

    public Task<ApiResult<PartyDto>> AddPartyAsync(Guid companyId, SavePartyRequest request) =>
        _writes.SaveAsync(() => _rules.AddPartyAsync(companyId, request),
            (user, queue) => store.AddPartyAsync(companyId, request, user, queue));

    public Task<ApiResult<PartyDto>> UpdatePartyAsync(Guid companyId, Guid partyId, SavePartyRequest request) =>
        _writes.SaveAsync(() => _rules.EditPartyAsync(companyId, partyId, request),
            (user, queue) => store.UpdatePartyAsync(companyId, partyId, request, user, queue));

    public Task<ApiResult<bool>> DeletePartyAsync(Guid companyId, Guid partyId) =>
        _writes.SaveAsync(() => _rules.DeletePartyAsync(companyId, partyId),
            (user, queue) => store.DeletePartyAsync(companyId, partyId, user, queue));

    public async Task<ApiResult<LedgerDto>> GetPartyLedgerAsync(Guid companyId, Guid partyId) =>
        (await store.GetPartyLedgerAsync(companyId, partyId, _rules.VisiblePartyTypes(companyId), _rules.VisibleTransactionTypes(companyId))).ToApi();

    public async Task<ApiResult<List<PartyCategoryDto>>> GetPartyCategoriesAsync(Guid companyId) =>
        DeviceRules.IsMember(session, companyId)
            ? (await store.GetPartyCategoriesAsync(companyId)).ToApi()
            : Refused<List<PartyCategoryDto>>("You are not a member of this company.");

    public Task<ApiResult<PartyCategoryDto>> AddPartyCategoryAsync(Guid companyId, SavePartyCategoryRequest request) =>
        _writes.SaveAsync(_rules.Has(companyId, Permission.SettingsFeatures, "You don't have permission to add party categories."),
            (user, queue) => store.AddPartyCategoryAsync(companyId, request, user, queue));

    public async Task<ApiResult<List<MoneyAccountDto>>> GetMoneyAccountsAsync(Guid companyId)
    {
        var denied = _rules.Has(companyId, Permission.AccountsView, NoAccounts);
        return denied is null
            ? (await store.GetMoneyAccountsAsync(companyId)).ToApi()
            : Refused<List<MoneyAccountDto>>(denied);
    }

    public async Task<ApiResult<MoneyAccountDto>> GetMoneyAccountAsync(Guid companyId, Guid accountId)
    {
        var denied = _rules.Has(companyId, Permission.AccountsView, NoAccounts);
        return denied is null
            ? (await store.GetMoneyAccountAsync(companyId, accountId)).ToApi()
            : Refused<MoneyAccountDto>(denied);
    }

    public Task<ApiResult<MoneyAccountDto>> AddMoneyAccountAsync(Guid companyId, SaveMoneyAccountRequest request) =>
        _writes.SaveAsync(() => _rules.AddMoneyAccountAsync(companyId, request),
            (user, queue) => store.AddMoneyAccountAsync(companyId, request, user, queue));

    public Task<ApiResult<MoneyAccountDto>> UpdateMoneyAccountAsync(Guid companyId, Guid accountId, SaveMoneyAccountRequest request) =>
        _writes.SaveAsync(() => _rules.EditMoneyAccountAsync(companyId, accountId, request),
            (user, queue) => store.UpdateMoneyAccountAsync(companyId, accountId, request, user, queue));

    public Task<ApiResult<bool>> DeleteMoneyAccountAsync(Guid companyId, Guid accountId) =>
        _writes.SaveAsync(_rules.Has(companyId, Permission.AccountsDelete, "You don't have permission to delete accounts."),
            (user, queue) => store.DeleteMoneyAccountAsync(companyId, accountId, user, queue));

    public async Task<ApiResult<LedgerDto>> GetAccountLedgerAsync(Guid companyId, Guid accountId)
    {
        var denied = _rules.Has(companyId, Permission.AccountsView, NoAccounts);
        return denied is null
            ? (await store.GetAccountLedgerAsync(companyId, accountId, _rules.VisibleTransactionTypes(companyId))).ToApi()
            : Refused<LedgerDto>(denied);
    }

    public async Task<ApiResult<List<CategoryDto>>> GetCategoriesAsync(Guid companyId)
    {
        var denied = _rules.Has(companyId, Permission.IncomeExpenseView, "You don't have permission to view income and expense heads.");
        return denied is null
            ? (await store.GetCategoriesAsync(companyId)).ToApi()
            : Refused<List<CategoryDto>>(denied);
    }

    public async Task<ApiResult<List<TransactionDto>>> GetTransactionsAsync(Guid companyId) =>
        (await store.GetTransactionsAsync(companyId, _rules.VisibleTransactionTypes(companyId))).ToApi();

    public async Task<ApiResult<TransactionDto>> GetTransactionAsync(Guid companyId, Guid transactionId) =>
        (await store.GetTransactionAsync(companyId, transactionId, _rules.VisibleTransactionTypes(companyId))).ToApi();

    public Task<ApiResult<TransactionDto>> AddTransactionAsync(Guid companyId, CreateTransactionRequest request) =>
        _writes.SaveAsync(() => _rules.AddEntryAsync(companyId, MasterValidation.ParseTransactionType(request.Type), request.Date),
            (user, queue) => store.AddTransactionAsync(companyId, request, user, queue,
                _rules.VisibleTransactionTypes(companyId)));

    public Task<ApiResult<TransactionDto>> UpdateTransactionAsync(Guid companyId, Guid transactionId, UpdateTransactionRequest request) =>
        _writes.SaveAsync(() => _rules.ChangeEntryAsync(companyId, transactionId, EntryAction.Edit, request.Date),
            (user, queue) => store.UpdateTransactionAsync(companyId, transactionId, request, user, queue,
                _rules.VisibleTransactionTypes(companyId)));

    public Task<ApiResult<bool>> DeleteTransactionAsync(Guid companyId, Guid transactionId) =>
        _writes.SaveAsync(() => _rules.ChangeEntryAsync(companyId, transactionId, EntryAction.Delete),
            (user, queue) => store.VoidTransactionAsync(companyId, transactionId, user, queue));
}

/// <summary>Offline-first balance adjustments and income/expense categories for MAUI.</summary>
public sealed class SqliteBookExtrasService(
    LocalBooksStore store,
    ISessionService session,
    ISyncService sync,
    TimeProvider? clock = null) : IBookExtrasApi
{
    private readonly DeviceRules _rules = new(session, store, clock ?? TimeProvider.System);

    private readonly DeviceWrites _writes = new(session, sync);

    public async Task<ApiResult<bool>> AdjustBalanceAsync(Guid companyId, Guid accountId, AdjustBalanceRequest request)
    {
        var userId = session.Me?.UserId;
        var target = await store.AdjustmentTargetAsync(companyId, accountId);
        if (userId != session.Me?.UserId) return new(false, "The active user has changed.", 403);
        if (target is not { } account) return new(false, "That account doesn't exist.", 404);

        if (_rules.Has(companyId, account.ViewPermission, "You don't have permission to view this account.") is { } hidden)
        {
            return new(false, hidden, 403);
        }

        var type = PostingRules.AdjustmentType(account.IsParty, request.Increase);
        return await _writes.SaveAsync(() => _rules.AddEntryAsync(companyId, type, request.Date),
            (user, queue) => store.AdjustBalanceAsync(companyId, accountId, request, user, queue));
    }

    public Task<ApiResult<CategoryDto>> AddCategoryAsync(Guid companyId, SaveCategoryRequest request) =>
        _writes.SaveAsync(_rules.Has(
                companyId, Permission.SettingsFeatures, "You don't have permission to add categories."),
            (user, queue) => store.AddCategoryAsync(companyId, request, user, queue));
}
