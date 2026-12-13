using Microsoft.AspNetCore.Http.HttpResults;
using RudhraLekha.Api.Security;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using static RudhraLekha.Api.Endpoints.BookHttpResults;

namespace RudhraLekha.Api.Endpoints;

/// <summary>
/// Balance adjustments (AGENT_PLAN § 5.2: Add/Reduce Money and party Adjust Balance) and new expense or income heads
/// (§ 5.1). Adjustments post through <see cref="BooksWriter"/>, so the same posting and entry rules apply; the server
/// picks the entry type and the system Adjustment account, which clients never see.
/// </summary>
public static class BookExtrasEndpoints
{
    public static void MapBookExtrasEndpoints(this IEndpointRouteBuilder app)
    {
        var company = app.MapGroup("/api/companies/{companyId:guid}").RequireAuthorization().RequireCompanyMember();
        company.MapPost("/accounts/{accountId:guid}/adjustments", Adjust);
        company.MapPost("/categories", CreateCategory).RequirePermission(Permission.SettingsFeatures);
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ProblemHttpResult>> Adjust(
        Guid companyId, Guid accountId, AdjustBalanceRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.CreateAdjustmentAsync(accountId, request);
        return result.Status switch
        {
            WriteStatus.Created or WriteStatus.Replayed => TypedResults.NoContent(),
            WriteStatus.NotFound => TypedResults.NotFound(),
            WriteStatus.Invalid => Invalid(result),
            WriteStatus.Forbidden => Forbidden(result.Error!),
            _ => Conflict(result.Error ?? "The adjustment couldn't be saved."),
        };
    }

    private static async Task<Results<Created<CategoryDto>, Ok<CategoryDto>, ValidationProblem, ProblemHttpResult>> CreateCategory(
        Guid companyId, SaveCategoryRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var writer = new BooksWriter(db, clock, companyId, await access.RequireMemberAsync());
        var result = await writer.CreateHeadCategoryAsync(request, CategoryAudit.Summary);
        if (result.Row is not Account account)
        {
            return CreateFailure<CategoryDto>(result);
        }

        var dto = BookDtos.Category(account);
        return result.Status == WriteStatus.Created
            ? TypedResults.Created($"/api/companies/{companyId}/categories/{account.Id}", dto)
            : TypedResults.Ok(dto);
    }
}
