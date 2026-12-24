using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

internal sealed partial class BooksWriter
{
    public Task<WriteResult> CreateCategoryAsync(SavePartyCategoryRequest request) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.SettingsFeatures))
        {
            return WriteResult.Forbidden("You don't have permission to add party categories.");
        }

        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        if (request.Id is { } requestedId && await db.PartyCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == requestedId) is { } existing)
        {
            return existing.CompanyId == companyId && !existing.IsDeleted
                ? new WriteResult(WriteStatus.Replayed, existing)
                : WriteResult.Conflict("That id is already in use.");
        }

        var name = request.Name.Trim();
        var names = await db.PartyCategories.AsNoTracking()
            .Where(c => c.CompanyId == companyId && !c.IsDeleted)
            .Select(c => c.Name)
            .ToListAsync();
        if (names.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return WriteResult.Conflict($"The category \"{name}\" already exists.");
        }

        var category = new PartyCategory { Id = request.Id ?? Guid.CreateVersion7(), CompanyId = companyId, Name = name };
        db.PartyCategories.Add(category);
        return new WriteResult(WriteStatus.Created, category);
    });

    public Task<WriteResult> CreatePartyAsync(SavePartyRequest request) => WriteAsync(async () =>
    {
        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        var type = MasterValidation.ParsePartyType(request.PartyType)!.Value;
        var (_, today) = await TodayAsync();
        var asOf = request.OpeningAsOf ?? today;
        if (MasterRules.CheckCreateParty(member, type, request.OpeningBalance, asOf, today) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        if (InvoiceRules.IsReservedAccountId(companyId, request.Id)) return WriteResult.Conflict("That id is already in use.");
        if (request.Id is { } requestedId && await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == requestedId) is { } existing)
        {
            return existing.CompanyId == companyId && existing.Type == AccountType.Party && !existing.IsDeleted
                ? new WriteResult(WriteStatus.Replayed, existing)
                : WriteResult.Conflict("That id is already in use.");
        }

        if (request.CategoryId is { } catId && !await db.HasPartyCategoryAsync(companyId, catId))
        {
            return WriteResult.Invalid("categoryId", "That party category doesn't exist.");
        }

        var party = new Account { Id = request.Id ?? Guid.CreateVersion7(), CompanyId = companyId, Name = request.Name, Type = AccountType.Party };
        AccountChanges.ApplyParty(party, request, type, asOf);
        db.Accounts.Add(party);
        AuditAccount(party, "Create", before: null);
        return new WriteResult(WriteStatus.Created, party);
    });

    public Task<WriteResult> UpdatePartyAsync(Guid partyId, SavePartyRequest request, long? expectedVersion) => WriteAsync(async () =>
    {
        var party = await db.Accounts.SingleOrDefaultAsync(a => a.Id == partyId && a.CompanyId == companyId && a.Type == AccountType.Party && !a.IsDeleted);
        if (party is null)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That party doesn't exist.");
        }

        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        var newType = MasterValidation.ParsePartyType(request.PartyType)!.Value;
        var side = MasterValidation.ParseOpeningSide(request.OpeningSide)!.Value;
        var (_, today) = await TodayAsync();
        var amountChanged = party.OpeningBalance != request.OpeningBalance || party.OpeningSide != side;
        var (asOf, openingChanged) = MasterRules.ResolveOpening(party.OpeningAsOf, request.OpeningAsOf, amountChanged, today);
        if (MasterRules.CheckEditParty(member, party.PartyType!.Value, newType, openingChanged, request.OpeningBalance, asOf, today) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        // D8 / AGENT_PLAN § 6.3: opening balance fields are money, so concurrent edits go to conflict review.
        // Non-money master fields use last-writer-wins with the previous value recorded in AuditLog.
        var basedOn = party.Version;
        if (expectedVersion is { } expected && expected != basedOn && openingChanged)
        {
            return WriteResult.Conflict("This party's opening balance was changed elsewhere since you opened it.");
        }

        if (request.CategoryId is { } catId && !await db.HasPartyCategoryAsync(companyId, catId))
        {
            return WriteResult.Invalid("categoryId", "That party category doesn't exist.");
        }

        var before = SnapshotAccount(party);
        AccountChanges.ApplyParty(party, request, newType, asOf);
        AuditAccount(party, expectedVersion is not null && expectedVersion != basedOn ? "ConflictLost" : "Update", before);
        return new WriteResult(WriteStatus.Saved, party);
    });

    public Task<WriteResult> DeletePartyAsync(Guid partyId, long? expectedVersion) => WriteAsync(async () =>
    {
        var party = await db.Accounts.SingleOrDefaultAsync(a => a.Id == partyId && a.CompanyId == companyId && a.Type == AccountType.Party);
        if (party is null || (party.IsDeleted && expectedVersion is null))
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That party doesn't exist.");
        }

        if (MasterRules.CheckDeleteParty(member, party.PartyType!.Value) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        if (party.IsDeleted)
        {
            return new WriteResult(WriteStatus.Replayed, party);
        }

        if (expectedVersion is { } expected && expected != party.Version)
        {
            return WriteResult.Conflict("This party was changed elsewhere before deletion.");
        }

        if (await db.IsAccountInUseAsync(companyId, partyId))
        {
            return WriteResult.Conflict(MasterRules.PartyInUse);
        }

        var before = SnapshotAccount(party);
        party.IsDeleted = true;
        AuditAccount(party, "Delete", before);
        return new WriteResult(WriteStatus.Saved, party);
    });

    public Task<WriteResult> CreateMoneyAccountAsync(SaveMoneyAccountRequest request) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.AccountsAdd))
        {
            return WriteResult.Forbidden("You don't have permission to add accounts.");
        }

        if (MasterValidation.Validate(request, isNew: true) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        var (_, today) = await TodayAsync();
        var asOf = request.OpeningAsOf ?? today;
        if (MasterRules.CheckMoneyAccountOpening(member, request.OpeningBalance, asOf, today) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        if (InvoiceRules.IsReservedAccountId(companyId, request.Id)) return WriteResult.Conflict("That id is already in use.");
        if (request.Id is { } requestedId && await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == requestedId) is { } existing)
        {
            return existing.CompanyId == companyId && existing.IsMoneyAccount && !existing.IsDeleted
                ? new WriteResult(WriteStatus.Replayed, existing)
                : WriteResult.Conflict("That id is already in use.");
        }

        var type = MasterValidation.ParseMoneyType(request.Type)!.Value;
        var account = new Account { Id = request.Id ?? Guid.CreateVersion7(), CompanyId = companyId, Name = request.Name };
        AccountChanges.ApplyMoneyAccount(account, request, type, asOf);
        db.Accounts.Add(account);
        AuditAccount(account, "Create", before: null);
        return new WriteResult(WriteStatus.Created, account);
    });

    public Task<WriteResult> UpdateMoneyAccountAsync(Guid accountId, SaveMoneyAccountRequest request, long? expectedVersion) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.AccountsEdit))
        {
            return WriteResult.Forbidden("You don't have permission to edit accounts.");
        }

        var account = await db.MoneyAccounts(companyId).SingleOrDefaultAsync(a => a.Id == accountId);
        if (account is null)
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That account doesn't exist.");
        }

        if (MasterValidation.Validate(request, isNew: false) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        var type = MasterValidation.ParseMoneyType(request.Type)!.Value;
        if (!AccountChanges.CanChangeType(account, type))
        {
            return WriteResult.Invalid("type", "This account's type can't be changed.");
        }

        var (_, today) = await TodayAsync();
        var amountChanged = Balances.SignedOpening(account) != request.OpeningBalance;
        var (asOf, openingChanged) = MasterRules.ResolveOpening(account.OpeningAsOf, request.OpeningAsOf, amountChanged, today);
        if (openingChanged && MasterRules.CheckMoneyAccountOpening(member, request.OpeningBalance, asOf, today) is { } denied)
        {
            return WriteResult.Forbidden(denied);
        }

        var basedOn = account.Version;
        if (expectedVersion is { } expected && expected != basedOn && openingChanged)
        {
            return WriteResult.Conflict("This account's opening balance was changed elsewhere since you opened it.");
        }

        var before = SnapshotAccount(account);
        AccountChanges.ApplyMoneyAccount(account, request, type, asOf);
        AuditAccount(account, expectedVersion is not null && expectedVersion != basedOn ? "ConflictLost" : "Update", before);
        return new WriteResult(WriteStatus.Saved, account);
    });

    public Task<WriteResult> DeleteMoneyAccountAsync(Guid accountId, long? expectedVersion) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.AccountsDelete))
        {
            return WriteResult.Forbidden("You don't have permission to delete accounts.");
        }

        var account = await db.MoneyAccounts(companyId, includeDeleted: true).SingleOrDefaultAsync(a => a.Id == accountId);
        if (account is null || (account.IsDeleted && expectedVersion is null))
        {
            return new WriteResult(WriteStatus.NotFound, Error: "That account doesn't exist.");
        }

        if (account.IsDeleted)
        {
            return new WriteResult(WriteStatus.Replayed, account);
        }

        if (expectedVersion is { } expected && expected != account.Version)
        {
            return WriteResult.Conflict("This account was changed elsewhere before deletion.");
        }

        var inUse = await db.IsAccountInUseAsync(companyId, accountId);
        if (MasterRules.CheckDeleteMoneyAccount(account, inUse) is { } blocked)
        {
            return WriteResult.Conflict(blocked);
        }

        var before = SnapshotAccount(account);
        account.IsDeleted = true;
        AuditAccount(account, "Delete", before);
        return new WriteResult(WriteStatus.Saved, account);
    });

    public Task<WriteResult> CreateHeadCategoryAsync(SaveCategoryRequest request, CategoryAudit audit) => WriteAsync(async () =>
    {
        if (!member.Has(Permission.SettingsFeatures))
        {
            return WriteResult.Forbidden("You don't have permission to add categories.");
        }

        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return WriteResult.Invalid(errors);
        }

        var name = request.Name.Trim();
        var headType = MasterValidation.ParseCategoryType(request.Type)!.Value;
        if (InvoiceRules.IsReservedAccountId(companyId, request.Id)) return WriteResult.Conflict("That id is already in use.");
        if (await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == request.Id) is { } existing)
        {
            return existing.CompanyId == companyId && existing.Type == headType && !existing.IsDeleted
                ? new WriteResult(WriteStatus.Replayed, existing)
                : WriteResult.Conflict("That id is already in use.");
        }

        if (await db.CategoryNameInUseAsync(companyId, headType, name))
        {
            return WriteResult.Conflict("There is already a category with that name.");
        }

        var account = new Account { Id = request.Id, CompanyId = companyId, Name = name, Type = headType };
        db.Accounts.Add(account);
        AuditAccount(account, "Create", before: null, audit);
        return new WriteResult(WriteStatus.Created, account);
    });
}
