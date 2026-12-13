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
/// Transactions and their attachments (AGENT_PLAN § 5.2, § 7, D15, D16). The access policy only proves
/// membership; each handler checks the permission for the entry's type, and every lookup is filtered by the
/// route's company. <see cref="PostingRules"/> decides which accounts fit, <see cref="EntryRules"/> who may
/// write. Every write is stamped with a server version, and every change to a transaction is audited.
/// </summary>
public static partial class TransactionEndpoints
{
    public static void MapTransactionEndpoints(this IEndpointRouteBuilder app)
    {
        var company = app.MapGroup("/api/companies/{companyId:guid}").RequireAuthorization().RequireCompanyMember();

        company.MapGet("/categories", ListCategories).RequirePermission(Permission.IncomeExpenseView);

        company.MapGet("/transactions", ListTransactions);
        company.MapGet("/transactions/{transactionId:guid}", GetTransaction);
        company.MapPost("/transactions", CreateTransaction);
        company.MapPut("/transactions/{transactionId:guid}", UpdateTransaction);
        company.MapDelete("/transactions/{transactionId:guid}", VoidTransaction);

        company.MapPost("/attachments", CreateAttachment);
        company.MapGet("/attachments/{id:guid}", GetAttachment);
        company.MapGet("/attachments", ListAttachments);
        company.MapDelete("/attachments/{id:guid}", DeleteAttachment);
    }

    // ---------------- Income and expense heads ----------------

    private static async Task<Ok<List<CategoryDto>>> ListCategories(Guid companyId, PostgresDbContext db)
    {
        var heads = await db.ActiveCategoriesAsync(companyId);
        return TypedResults.Ok(heads.Select(BookDtos.Category).ToList());
    }

    // ---------------- Transactions ----------------

    private static async Task<Ok<List<TransactionDto>>> ListTransactions(
        Guid companyId, CompanyAccess access, PostgresDbContext db, Guid? accountId, DateOnly? fromDate, DateOnly? toDate)
    {
        var member = await access.RequireMemberAsync();
        var visible = Enum.GetValues<TransactionType>().Where(t => member.Has(EntryRules.ViewPermissionFor(t))).ToList();

        var query = db.PostedTransactions(companyId).Where(t => visible.Contains(t.Type));
        if (accountId is { } account)
        {
            query = query.Where(t => t.FromAccountId == account || t.ToAccountId == account);
        }

        if (fromDate is { } from)
        {
            query = query.Where(t => t.Date >= from);
        }

        if (toDate is { } to)
        {
            query = query.Where(t => t.Date <= to);
        }

        var transactions = await query.OrderByDescending(t => t.Date).ThenByDescending(t => t.CreatedAtUtc).ToListAsync();
        return TypedResults.Ok(transactions.Select(BookDtos.Transaction).ToList());
    }

    private static async Task<Results<Ok<TransactionDto>, NotFound, ProblemHttpResult>> GetTransaction(
        Guid companyId, Guid transactionId, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        var transaction = await FindAsync(db, companyId, transactionId);
        if (transaction is null)
        {
            return TypedResults.NotFound();
        }

        return member.Has(EntryRules.ViewPermissionFor(transaction.Type))
            ? TypedResults.Ok(BookDtos.Transaction(transaction))
            : Forbidden("You don't have permission to view this entry.");
    }

    private static async Task<Results<Created<TransactionDto>, Ok<TransactionDto>, ValidationProblem, ProblemHttpResult>> CreateTransaction(
        Guid companyId, CreateTransactionRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.CreateTransactionAsync(request);
        return result.Status switch
        {
            WriteStatus.Created => TypedResults.Created(
                $"/api/companies/{companyId}/transactions/{result.Row!.Id}", BookDtos.Transaction((Transaction)result.Row)),
            WriteStatus.Replayed => TypedResults.Ok(BookDtos.Transaction((Transaction)result.Row!)),
            WriteStatus.PossibleDuplicate => DuplicateWarning(result.Duplicates!),
            WriteStatus.Invalid => Invalid(result),
            WriteStatus.Forbidden => Forbidden(result.Error!),
            _ => Conflict(result.Error!),
        };
    }

    private static async Task<Results<Ok<TransactionDto>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateTransaction(
        Guid companyId, Guid transactionId, UpdateTransactionRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.UpdateTransactionAsync(transactionId, request, expectedVersion: null);
        return result.Status switch
        {
            WriteStatus.Saved => TypedResults.Ok(BookDtos.Transaction((Transaction)result.Row!)),
            WriteStatus.PossibleDuplicate => DuplicateWarning(result.Duplicates!),
            WriteStatus.NotFound => TypedResults.NotFound(),
            WriteStatus.Invalid => Invalid(result),
            WriteStatus.Forbidden => Forbidden(result.Error!),
            _ => Conflict(result.Error!),
        };
    }

    private static ProblemHttpResult DuplicateWarning(IReadOnlyList<Transaction> matches) =>
        TypedResults.Problem(
            type: DuplicateTransactionWarning.ProblemType,
            title: "Possible duplicate entry",
            detail: "A posted entry already has this party, date and amount.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?>
            {
                ["duplicateWarning"] = new DuplicateTransactionWarning(matches.Select(BookDtos.Transaction).ToList()),
            });

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> VoidTransaction(
        Guid companyId, Guid transactionId, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        return DeleteResult(await writer.VoidTransactionAsync(transactionId, expectedVersion: null));
    }

    private static Task<Transaction?> FindAsync(PostgresDbContext db, Guid companyId, Guid id) =>
        db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id && t.CompanyId == companyId && !t.IsDeleted);
}
