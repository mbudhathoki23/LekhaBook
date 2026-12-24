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
/// Sales and purchase documents and the product list (D50–D57). The access policy proves membership; the kind of the
/// document decides which permission is needed, and every lookup is filtered by the route's company.
/// </summary>
public static class InvoiceEndpoints
{
    public static void MapInvoiceEndpoints(this IEndpointRouteBuilder app)
    {
        var company = app.MapGroup("/api/companies/{companyId:guid}").RequireAuthorization().RequireCompanyMember();
        company.MapGet("/invoices", List);
        company.MapGet("/invoices/{id:guid}", Get);
        company.MapPost("/invoices", Create);
        company.MapPut("/invoices/{id:guid}", Update);
        company.MapDelete("/invoices/{id:guid}", Void);

        company.MapGet("/products", ListProducts).RequirePermission(Permission.ProductsView);
        company.MapPost("/products", CreateProduct);
        company.MapPut("/products/{id:guid}", UpdateProduct);
        company.MapDelete("/products/{id:guid}", DeleteProduct);
    }

    private static async Task<Ok<List<InvoiceSummaryDto>>> List(Guid companyId, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        var visible = Enum.GetValues<InvoiceKind>().Where(k => member.Has(InvoiceRules.ViewPermission(k))).ToList();
        var converted = await db.ConversionsAsync(companyId);
        var rows = await db.InvoiceHeadersAsync(companyId, visible);
        return TypedResults.Ok(rows.Select(i => InvoiceChanges.Summary(i, Find(converted, i.Id))).ToList());
    }

    private static async Task<Results<Ok<InvoiceDto>, NotFound, ProblemHttpResult>> Get(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db)
    {
        var member = await access.RequireMemberAsync();
        if (await db.FindInvoiceAsync(companyId, id) is not { } invoice) return TypedResults.NotFound();
        return member.Has(InvoiceRules.ViewPermission(invoice.Kind))
            ? TypedResults.Ok(await DtoAsync(db, invoice))
            : Forbidden("You don't have permission to view this document.");
    }

    private static async Task<Results<Ok<InvoiceDto>, NotFound, ValidationProblem, ProblemHttpResult>> Create(
        Guid companyId, SaveInvoiceRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock) =>
        await RespondAsync(db, await Writer(db, clock, companyId, await access.RequireMemberAsync()).CreateInvoiceAsync(request));

    private static async Task<Results<Ok<InvoiceDto>, NotFound, ValidationProblem, ProblemHttpResult>> Update(
        Guid companyId, Guid id, SaveInvoiceRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock) =>
        await RespondAsync(db, await Writer(db, clock, companyId, await access.RequireMemberAsync())
            .UpdateInvoiceAsync(id, request, expectedVersion: null));

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> Void(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db, TimeProvider clock) =>
        DeleteResult(await Writer(db, clock, companyId, await access.RequireMemberAsync()).VoidInvoiceAsync(id, expectedVersion: null));

    private static async Task<Ok<List<ProductDto>>> ListProducts(Guid companyId, PostgresDbContext db)
    {
        var products = await db.ProductsAsync(companyId);
        return TypedResults.Ok(products.Select(ProductChanges.Dto).ToList());
    }

    private static async Task<Results<Ok<ProductDto>, NotFound, ValidationProblem, ProblemHttpResult>> CreateProduct(
        Guid companyId, SaveProductRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock) =>
        Respond(await Writer(db, clock, companyId, await access.RequireMemberAsync()).CreateProductAsync(request));

    private static async Task<Results<Ok<ProductDto>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateProduct(
        Guid companyId, Guid id, SaveProductRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock) =>
        Respond(await Writer(db, clock, companyId, await access.RequireMemberAsync()).UpdateProductAsync(id, request, expectedVersion: null));

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> DeleteProduct(
        Guid companyId, Guid id, CompanyAccess access, PostgresDbContext db, TimeProvider clock) =>
        DeleteResult(await Writer(db, clock, companyId, await access.RequireMemberAsync()).DeleteProductAsync(id, expectedVersion: null));

    private static BooksWriter Writer(PostgresDbContext db, TimeProvider clock, Guid companyId, CompanyMember member) =>
        new(db, clock, companyId, member);

    private static async Task<Results<Ok<InvoiceDto>, NotFound, ValidationProblem, ProblemHttpResult>> RespondAsync(
        PostgresDbContext db, WriteResult result) => result.Status switch
    {
        WriteStatus.Created or WriteStatus.Saved or WriteStatus.Replayed => TypedResults.Ok(await DtoAsync(db, (Invoice)result.Row!)),
        WriteStatus.NotFound => TypedResults.NotFound(),
        WriteStatus.Invalid => Invalid(result),
        WriteStatus.Forbidden => Forbidden(result.Error!),
        _ => Conflict(result.Error!),
    };

    private static Results<Ok<ProductDto>, NotFound, ValidationProblem, ProblemHttpResult> Respond(WriteResult result) => result.Status switch
    {
        WriteStatus.Created or WriteStatus.Saved or WriteStatus.Replayed => TypedResults.Ok(ProductChanges.Dto((Product)result.Row!)),
        WriteStatus.NotFound => TypedResults.NotFound(),
        WriteStatus.Invalid => Invalid(result),
        WriteStatus.Forbidden => Forbidden(result.Error!),
        _ => Conflict(result.Error!),
    };

    private static async Task<InvoiceDto> DtoAsync(PostgresDbContext db, Invoice invoice) =>
        InvoiceChanges.Dto(invoice, invoice.Kind.IsProforma()
            ? Find(await db.ConversionsAsync(invoice.CompanyId, invoice.Id), invoice.Id)
            : null);

    private static (Guid, string?)? Find(Dictionary<Guid, (Guid Id, string? Number)> converted, Guid id) =>
        converted.TryGetValue(id, out var target) ? target : null;
}
