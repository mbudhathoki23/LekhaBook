using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    public async Task<LocalResult<List<PartyDto>>> GetPartiesAsync(Guid companyId, IReadOnlySet<PartyType> visibleTypes, CancellationToken ct = default)
    {
        if (visibleTypes.Count == 0)
        {
            return LocalResult<List<PartyDto>>.Forbidden("You don't have permission to view parties.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var parties = await db.GetPartiesAsync(companyId, visibleTypes, ct);
        var balances = await db.GetBalancesAsync(companyId, ct);
        var categories = await db.CategoryNamesAsync(companyId, ct);

        return LocalResult<List<PartyDto>>.Success(BookDtos.Parties(parties, balances, categories));
    }

    public async Task<LocalResult<PartyDto>> GetPartyAsync(Guid companyId, Guid partyId, IReadOnlySet<PartyType> visibleTypes, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var party = await db.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == partyId && a.CompanyId == companyId && a.Type == AccountType.Party && !a.IsDeleted, ct);
        if (party is null)
        {
            return LocalResult<PartyDto>.NotFound();
        }

        if (party.PartyType is not { } pt || !visibleTypes.Contains(pt))
        {
            return LocalResult<PartyDto>.Forbidden("You don't have permission to view this party.");
        }

        var category = await db.PartyCategoryNameAsync(party, ct);
        var balance = await db.GetBalanceAsync(party, ct);
        return LocalResult<PartyDto>.Success(BookDtos.Party(party, balance, category));
    }

    public async Task<LocalResult<PartyDto>> AddPartyAsync(Guid companyId, SavePartyRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return LocalResult<PartyDto>.BadRequest(JoinErrors(errors));
        }

        var id = request.Id ?? Guid.CreateVersion7();
        var type = MasterValidation.ParsePartyType(request.PartyType)!.Value;

        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<PartyDto>.UserChanged();

        if (await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) is { } existing)
        {
            if (existing.CompanyId == companyId && existing.Type == AccountType.Party && !existing.IsDeleted)
            {
                var existingCategory = await db.PartyCategoryNameAsync(existing, ct);
                return LocalResult<PartyDto>.Success(BookDtos.Party(existing, await db.GetBalanceAsync(existing, ct), existingCategory));
            }

            return LocalResult<PartyDto>.Conflict("That id is already in use.");
        }

        if (request.CategoryId is { } catId && !await db.HasPartyCategoryAsync(companyId, catId, ct))
        {
            return LocalResult<PartyDto>.BadRequest("That party category doesn't exist.");
        }

        var today = await CompanyTodayAsync(db, companyId, ct);
        var asOf = request.OpeningAsOf ?? today;
        var now = UtcNow;
        var party = new Account { Id = id, CompanyId = companyId, Name = request.Name, Type = AccountType.Party };
        AccountChanges.ApplyParty(party, request, type, asOf);
        StampCreated(party, now, userId);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Accounts.Add(party);
        if (enqueueOutbox)
        {
            OutboxWriter.Add(db, party, SyncEntityType.Party, SyncOperation.Create,
                request with { Id = id, OpeningAsOf = asOf });
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var category = await db.PartyCategoryNameAsync(party, ct);
        return LocalResult<PartyDto>.Success(BookDtos.Party(party, Balances.SignedOpening(party), category), 201);
    }

    public async Task<LocalResult<PartyDto>> UpdatePartyAsync(Guid companyId, Guid partyId, SavePartyRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return LocalResult<PartyDto>.BadRequest(JoinErrors(errors));
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<PartyDto>.UserChanged();

        var party = await db.Accounts.SingleOrDefaultAsync(a => a.Id == partyId && a.CompanyId == companyId && a.Type == AccountType.Party && !a.IsDeleted, ct);
        if (party is null)
        {
            return LocalResult<PartyDto>.NotFound();
        }

        if (request.CategoryId is { } catId && !await db.HasPartyCategoryAsync(companyId, catId, ct))
        {
            return LocalResult<PartyDto>.BadRequest("That party category doesn't exist.");
        }

        var newType = MasterValidation.ParsePartyType(request.PartyType)!.Value;
        var side = MasterValidation.ParseOpeningSide(request.OpeningSide)!.Value;
        var today = await CompanyTodayAsync(db, companyId, ct);
        var amountChanged = party.OpeningBalance != request.OpeningBalance || party.OpeningSide != side;
        var (asOf, _) = MasterRules.ResolveOpening(party.OpeningAsOf, request.OpeningAsOf, amountChanged, today);
        var now = UtcNow;

        AccountChanges.ApplyParty(party, request, newType, asOf);
        party.UpdatedAtUtc = now;
        party.UpdatedBy = userId;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            var effective = request with { Id = partyId, OpeningAsOf = asOf };
            await OutboxWriter.EditAsync(db, party, SyncEntityType.Party, effective,
                new SyncPartyUpdatePayload(partyId, effective), ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var category = await db.PartyCategoryNameAsync(party, ct);
        return LocalResult<PartyDto>.Success(BookDtos.Party(party, await db.GetBalanceAsync(party, ct), category));
    }

    public async Task<LocalResult<bool>> DeletePartyAsync(Guid companyId, Guid partyId, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<bool>.UserChanged();

        var party = await db.Accounts.SingleOrDefaultAsync(a => a.Id == partyId && a.CompanyId == companyId && a.Type == AccountType.Party && !a.IsDeleted, ct);
        if (party is null)
        {
            return LocalResult<bool>.NotFound();
        }

        if (await db.IsUsedByTransactionsAsync(companyId, partyId, ct))
        {
            return LocalResult<bool>.Conflict(MasterRules.PartyInUse);
        }

        var now = UtcNow;
        party.IsDeleted = true;
        party.UpdatedAtUtc = now;
        party.UpdatedBy = userId;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (enqueueOutbox)
        {
            await OutboxWriter.RemoveAsync(db, party, SyncEntityType.Party, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<bool>.Success(true, 204);
    }

    public async Task<LocalResult<LedgerDto>> GetPartyLedgerAsync(Guid companyId, Guid partyId, IReadOnlySet<PartyType> visiblePartyTypes, IReadOnlySet<TransactionType> visibleTxnTypes, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ledger = await db.GetLedgerAsync(companyId, partyId, ct);
        if (ledger is null || ledger.Account.Type != AccountType.Party)
        {
            return LocalResult<LedgerDto>.NotFound();
        }

        if (ledger.Account.PartyType is not { } pt || !visiblePartyTypes.Contains(pt))
        {
            return LocalResult<LedgerDto>.Forbidden("You don't have permission to view this party.");
        }

        return LocalResult<LedgerDto>.Success(await BuildLedgerDtoAsync(db, ledger, visibleTxnTypes, ct));
    }

    // ---------------- Party categories ----------------

    public async Task<LocalResult<List<PartyCategoryDto>>> GetPartyCategoriesAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var categories = await db.PartyCategories.AsNoTracking()
            .Where(c => c.CompanyId == companyId && !c.IsDeleted)
            .OrderBy(c => c.Name)
            .Select(c => new PartyCategoryDto(c.Id, c.Name))
            .ToListAsync(ct);
        return LocalResult<List<PartyCategoryDto>>.Success(categories);
    }

    public async Task<LocalResult<PartyCategoryDto>> AddPartyCategoryAsync(Guid companyId, SavePartyCategoryRequest request, Guid userId, bool enqueueOutbox, CancellationToken ct = default)
    {
        if (MasterValidation.Validate(request) is { Count: > 0 } errors)
        {
            return LocalResult<PartyCategoryDto>.BadRequest(JoinErrors(errors));
        }

        var id = request.Id ?? Guid.CreateVersion7();
        var name = request.Name.Trim();
        using var held = await LockQueueAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<PartyCategoryDto>.UserChanged();

        if (await db.PartyCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct) is { } existing)
        {
            return existing.CompanyId == companyId && !existing.IsDeleted
                ? LocalResult<PartyCategoryDto>.Success(new PartyCategoryDto(existing.Id, existing.Name))
                : LocalResult<PartyCategoryDto>.Conflict("That id is already in use.");
        }

        var existingNames = await db.PartyCategories.AsNoTracking()
            .Where(c => c.CompanyId == companyId && !c.IsDeleted)
            .Select(c => c.Name)
            .ToListAsync(ct);
        if (existingNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return LocalResult<PartyCategoryDto>.Conflict($"The category \"{name}\" already exists.");
        }

        var now = UtcNow;
        var cat = new PartyCategory
        {
            Id = id,
            CompanyId = companyId,
            Name = name,
        };
        StampCreated(cat, now, userId);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.PartyCategories.Add(cat);
        if (enqueueOutbox)
        {
            OutboxWriter.Add(db, cat, SyncEntityType.PartyCategory, SyncOperation.Create,
                new SavePartyCategoryRequest(name, id));
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return LocalResult<PartyCategoryDto>.Success(new PartyCategoryDto(cat.Id, cat.Name), 201);
    }
}
