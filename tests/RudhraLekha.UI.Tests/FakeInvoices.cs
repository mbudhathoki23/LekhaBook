using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

/// <summary>Documents and products in memory. What the form sends is kept for the test to check.</summary>
internal sealed class FakeInvoices : IInvoiceService
{
    public List<InvoiceDto> Saved { get; } = [];
    public List<ProductDto> Products { get; } = [];
    public List<SaveInvoiceRequest> Added { get; } = [];
    public List<SaveInvoiceRequest> Updated { get; } = [];
    public List<Guid> Voided { get; } = [];
    public bool FailNext { get; set; }

    /// <summary>The next save arrives, but its reply is lost.</summary>
    public bool LoseReply { get; set; }

    public static InvoiceDto Document(SaveInvoiceRequest r, string? number = "INV-2083/84-0001", string status = "Posted", string party = "Buyer") => new(
        new(r.Id, r.Kind, number, r.Date, r.DueDate, r.PartyId, party, "300000001", r.SupplierBillNo, r.Totals, true, status, null, null, Guid.Empty, DateTime.UtcNow),
        "Pokhara", r.Remarks, r.DiscountType, r.DiscountValue, r.SourceInvoiceId,
        [.. r.Lines.Select(l => new InvoiceLineDto(l.ProductId, l.Description, l.Quantity, l.Unit, l.Rate, l.DiscountType, l.DiscountValue,
            l.Taxable, l.TaxRate, l.Quantity * l.Rate, 0, l.Quantity * l.Rate, 0))]);

    public Task<ApiResult<List<InvoiceSummaryDto>>> GetInvoicesAsync(Guid companyId) => Ok(Saved.Select(d => d.Summary).ToList());

    public Task<ApiResult<InvoiceDto>> GetInvoiceAsync(Guid companyId, Guid invoiceId) => Saved.FirstOrDefault(d => d.Summary.Id == invoiceId) is { } found
        ? Ok(found)
        : Task.FromResult(new ApiResult<InvoiceDto>(null, "Not found", 404));

    public Task<ApiResult<InvoiceDto>> AddInvoiceAsync(Guid companyId, SaveInvoiceRequest request)
    {
        Added.Add(request);
        if (Saved.FirstOrDefault(d => d.Summary.Id == request.Id) is { } first) return Ok(first); // as the server answers a repeat
        if (LoseReply)
        {
            (LoseReply, FailNext) = (false, true);
            Saved.Add(Document(request));
        }

        return SaveAsync(request);
    }

    public Task<ApiResult<InvoiceDto>> UpdateInvoiceAsync(Guid companyId, Guid invoiceId, SaveInvoiceRequest request)
    {
        Updated.Add(request);
        return SaveAsync(request);
    }

    private Task<ApiResult<InvoiceDto>> SaveAsync(SaveInvoiceRequest request)
    {
        if (!FailNext) return Ok(Document(request));
        FailNext = false;
        return Task.FromResult(new ApiResult<InvoiceDto>(null, "No connection.", 0));
    }

    public Task<ApiResult<bool>> VoidInvoiceAsync(Guid companyId, Guid invoiceId)
    {
        Voided.Add(invoiceId);
        return Ok(true);
    }

    public Task<ApiResult<List<ProductDto>>> GetProductsAsync(Guid companyId) => Ok(Products);

    public List<SaveProductRequest> SavedProducts { get; } = [];

    public Task<ApiResult<ProductDto>> AddProductAsync(Guid companyId, SaveProductRequest r)
    {
        SavedProducts.Add(r);
        return Ok(new ProductDto(r.Id!.Value, r.Name, r.Unit, r.SaleRate, r.PurchaseRate, r.Taxable, r.IsActive));
    }

    public Task<ApiResult<ProductDto>> UpdateProductAsync(Guid companyId, Guid productId, SaveProductRequest r) => AddProductAsync(companyId, r);

    public Task<ApiResult<bool>> DeleteProductAsync(Guid companyId, Guid productId) => Ok(true);

    private static Task<ApiResult<T>> Ok<T>(T value) => Task.FromResult(new ApiResult<T>(value, null, 200));
}
