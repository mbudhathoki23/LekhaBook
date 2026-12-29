using Microsoft.AspNetCore.Http.HttpResults;
using RudhraLekha.Api.Security;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

/// <summary>The stock reports (D71), worked out from the products and documents of the route's company on every call.</summary>
public static class StockEndpoints
{
    public static void MapStockEndpoints(this IEndpointRouteBuilder app)
    {
        var company = app.MapGroup("/api/companies/{companyId:guid}").RequireAuthorization().RequireCompanyMember();
        var stock = company.MapGroup("/stock");
        foreach (var permission in StockRules.ReportPermissions) stock.RequirePermission(permission);
        stock.MapGet("/summary", Summary);
        stock.MapGet("/valuation", Valuation);
        stock.MapGet("/products/{id:guid}", Ledger);

        company.MapGet("/products/{id:guid}/on-documents", IsOnDocuments).RequirePermission(Permission.ProductsView);
    }

    private static async Task<Ok<List<StockSummaryRowDto>>> Summary(
        Guid companyId, PostgresDbContext db, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        TypedResults.Ok(StockReports.Summary(await db.StockAsync(companyId, to, withDocuments: false, ct: ct), new ReportRange(from, to)));

    private static async Task<Ok<StockValuationDto>> Valuation(Guid companyId, PostgresDbContext db, DateOnly? asOf, CancellationToken ct) =>
        TypedResults.Ok(StockReports.Valuation(await db.StockAsync(companyId, asOf, ct: ct), asOf));

    private static async Task<Results<Ok<StockLedgerDto>, NotFound>> Ledger(
        Guid companyId, Guid id, PostgresDbContext db, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        StockReports.Ledger(await db.StockAsync(companyId, to, id, ct: ct), id, new ReportRange(from, to)) is { } ledger
            ? TypedResults.Ok(ledger)
            : TypedResults.NotFound();

    private static async Task<Ok<bool>> IsOnDocuments(Guid companyId, Guid id, PostgresDbContext db, CancellationToken ct) =>
        TypedResults.Ok(await db.IsProductOnDocumentsAsync(companyId, id, ct));
}
