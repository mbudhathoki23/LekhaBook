using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using static RudhraLekha.Api.Endpoints.BookHttpResults;

namespace RudhraLekha.Api.Endpoints;

/// <summary>
/// Parties, money accounts and party categories (AGENT_PLAN § 5.1, D14). Every lookup is filtered by the
/// route's company as well as the id, because the access policy only proves membership. Every write
/// is stamped with a server version and audited.
/// </summary>
public static class MasterEndpoints
{
    public static void MapMasterEndpoints(this IEndpointRouteBuilder app)
    {
        var company = app.MapGroup("/api/companies/{companyId:guid}").RequireAuthorization().RequireCompanyMember();

        // Party permissions depend on the party's type (customer/supplier), so the handlers check them.
        company.MapGet("/parties", ListParties);
        company.MapGet("/parties/{id:guid}", GetParty);
        company.MapPost("/parties", CreateParty);
        company.MapPut("/parties/{id:guid}", UpdateParty);
        company.MapDelete("/parties/{id:guid}", DeleteParty);
        company.MapGet("/parties/{id:guid}/ledger", PartyLedger);

        company.MapGet("/party-categories", ListCategories);
        company.MapPost("/party-categories", CreateCategory).RequirePermission(Permission.SettingsFeatures);

        company.MapGet("/accounts", ListAccounts).RequirePermission(Permission.AccountsView);
        company.MapGet("/accounts/{id:guid}", GetAccount).RequirePermission(Permission.AccountsView);
        company.MapPost("/accounts", CreateAccount).RequirePermission(Permission.AccountsAdd);
        company.MapPut("/accounts/{id:guid}", UpdateAccount).RequirePermission(Permission.AccountsEdit);
        company.MapDelete("/accounts/{id:guid}", DeleteAccount).RequirePermission(Permission.AccountsDelete);
        company.MapGet("/accounts/{id:guid}/ledger", AccountLedger).RequirePermission(Permission.AccountsView);
    }

    // ---------------- Parties ----------------

    private static async Task<Results<Ok<List<PartyDto>>, ProblemHttpResult>> ListParties(
        Guid companyId, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        var visible = Enum.GetValues<PartyType>()
            .Where(t => member.Has(MasterRules.PartyViewPermission(t)))
            .ToList();
        if (visible.Count == 0)
        {
            return Forbidden("You don't have permission to view parties.");
        }

        var parties = await db.GetPartiesAsync(companyId, visible);
        var balances = await db.GetBalancesAsync(companyId);
        var categories = await db.CategoryNamesAsync(companyId);

        return TypedResults.Ok(BookDtos.Parties(parties, balances, categories));
    }

    private static async Task<Results<Ok<PartyDto>, NotFound, ProblemHttpResult>> GetParty(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        var party = await db.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == id && a.CompanyId == companyId && a.Type == AccountType.Party && !a.IsDeleted);
        if (party is null)
        {
            return TypedResults.NotFound();
        }

        if (!member.Has(MasterRules.PartyViewPermission(party.PartyType!.Value)))
        {
            return Forbidden("You don't have permission to view this party.");
        }

        return TypedResults.Ok(await PartyDtoAsync(db, party));
    }

    private static async Task<Results<Created<PartyDto>, Ok<PartyDto>, ValidationProblem, ProblemHttpResult>> CreateParty(
        Guid companyId, SavePartyRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.CreatePartyAsync(request);
        if (result.Row is not Account account)
        {
            return CreateFailure<PartyDto>(result);
        }

        var dto = await PartyDtoAsync(db, account);
        return result.Status == WriteStatus.Created
            ? TypedResults.Created($"/api/companies/{companyId}/parties/{account.Id}", dto)
            : TypedResults.Ok(dto);
    }

    private static async Task<Results<Ok<PartyDto>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateParty(
        Guid companyId, Guid id, SavePartyRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.UpdatePartyAsync(id, request, expectedVersion: null);
        return result.Status switch
        {
            WriteStatus.Saved when result.Row is Account party => TypedResults.Ok(await PartyDtoAsync(db, party)),
            WriteStatus.NotFound => TypedResults.NotFound(),
            WriteStatus.Invalid => Invalid(result),
            WriteStatus.Forbidden => Forbidden(result.Error!),
            _ => Conflict(result.Error!),
        };
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> DeleteParty(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.DeletePartyAsync(id, expectedVersion: null);
        return DeleteResult(result);
    }

    private static async Task<Results<Ok<LedgerDto>, NotFound, ProblemHttpResult>> PartyLedger(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        var ledger = await db.GetLedgerAsync(companyId, id);
        if (ledger is null || ledger.Account.Type != AccountType.Party)
        {
            return TypedResults.NotFound();
        }

        if (!member.Has(MasterRules.PartyViewPermission(ledger.Account.PartyType!.Value)))
        {
            return Forbidden("You don't have permission to view this party.");
        }

        return TypedResults.Ok(await LedgerDtoAsync(db, member, ledger));
    }

    // ---------------- Party categories ----------------

    private static async Task<Ok<List<PartyCategoryDto>>> ListCategories(Guid companyId, PostgresDbContext db)
    {
        var categories = await db.PartyCategories.AsNoTracking()
            .Where(c => c.CompanyId == companyId && !c.IsDeleted)
            .OrderBy(c => c.Name)
            .Select(c => new PartyCategoryDto(c.Id, c.Name))
            .ToListAsync();
        return TypedResults.Ok(categories);
    }

    private static async Task<Results<Created<PartyCategoryDto>, Ok<PartyCategoryDto>, ValidationProblem, ProblemHttpResult>> CreateCategory(
        Guid companyId, SavePartyCategoryRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.CreateCategoryAsync(request);
        if (result.Row is not PartyCategory category)
        {
            return CreateFailure<PartyCategoryDto>(result);
        }

        var dto = new PartyCategoryDto(category.Id, category.Name);
        return result.Status == WriteStatus.Created
            ? TypedResults.Created($"/api/companies/{companyId}/party-categories/{category.Id}", dto)
            : TypedResults.Ok(dto);
    }

    // ---------------- Money accounts ----------------

    private static async Task<Ok<List<MoneyAccountDto>>> ListAccounts(Guid companyId, PostgresDbContext db)
    {
        var accounts = await db.MoneyAccounts(companyId).AsNoTracking().ToListAsync();
        var balances = await db.GetBalancesAsync(companyId);
        return TypedResults.Ok(BookDtos.MoneyAccounts(accounts, balances));
    }

    private static async Task<Results<Ok<MoneyAccountDto>, NotFound>> GetAccount(Guid companyId, Guid id, PostgresDbContext db)
    {
        var account = await db.MoneyAccounts(companyId).AsNoTracking().SingleOrDefaultAsync(a => a.Id == id);
        return account is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(BookDtos.MoneyAccount(account, await db.GetBalanceAsync(account)));
    }

    private static async Task<Results<Created<MoneyAccountDto>, Ok<MoneyAccountDto>, ValidationProblem, ProblemHttpResult>> CreateAccount(
        Guid companyId, SaveMoneyAccountRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.CreateMoneyAccountAsync(request);
        if (result.Row is not Account account)
        {
            return CreateFailure<MoneyAccountDto>(result);
        }

        var balance = result.Status == WriteStatus.Created
            ? Balances.SignedOpening(account)
            : await db.GetBalanceAsync(account);
        var dto = BookDtos.MoneyAccount(account, balance);
        return result.Status == WriteStatus.Created
            ? TypedResults.Created($"/api/companies/{companyId}/accounts/{account.Id}", dto)
            : TypedResults.Ok(dto);
    }

    private static async Task<Results<Ok<MoneyAccountDto>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAccount(
        Guid companyId, Guid id, SaveMoneyAccountRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.UpdateMoneyAccountAsync(id, request, expectedVersion: null);
        return result.Status switch
        {
            WriteStatus.Saved when result.Row is Account account =>
                TypedResults.Ok(BookDtos.MoneyAccount(account, await db.GetBalanceAsync(account))),
            WriteStatus.NotFound => TypedResults.NotFound(),
            WriteStatus.Invalid => Invalid(result),
            WriteStatus.Forbidden => Forbidden(result.Error!),
            _ => Conflict(result.Error!),
        };
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> DeleteAccount(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.DeleteMoneyAccountAsync(id, expectedVersion: null);
        return DeleteResult(result);
    }

    private static async Task<Results<Ok<LedgerDto>, NotFound>> AccountLedger(Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        var ledger = await db.GetLedgerAsync(companyId, id);
        return ledger is null || !ledger.Account.IsMoneyAccount
            ? TypedResults.NotFound()
            : TypedResults.Ok(await LedgerDtoAsync(db, member, ledger));
    }

    // ---------------- Helpers ----------------

    private static async Task<PartyDto> PartyDtoAsync(PostgresDbContext db, Account party)
    {
        var category = await db.PartyCategoryNameAsync(party);
        return BookDtos.Party(party, await db.GetBalanceAsync(party), category);
    }

    /// <summary>
    /// The statement with each line's proof. All the ledger's attachments come in one query. A line shows them only to
    /// a member who may view that kind of entry, the same rule GetAttachment uses.
    /// </summary>
    private static async Task<LedgerDto> LedgerDtoAsync(PostgresDbContext db, CompanyMember member, AccountLedger ledger)
    {
        var attachments = await db.GetLedgerAttachmentsAsync(ledger);
        var lines = BookDtos.LedgerLines(ledger.Lines, ledger.OtherSide, attachments,
            type => member.Has(EntryRules.ViewPermissionFor(type)));
        return new(ledger.Account.Id, Balances.SignedOpening(ledger.Account), ledger.Account.OpeningAsOf, lines, ledger.ClosingBalance);
    }
}
