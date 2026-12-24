using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

public sealed class InvoiceApi(RudhraLekhaApi api) : IInvoiceService
{
    private static string Invoices(Guid companyId) => $"/api/companies/{companyId}/invoices";

    private static string Products(Guid companyId) => $"/api/companies/{companyId}/products";

    public Task<ApiResult<List<InvoiceSummaryDto>>> GetInvoicesAsync(Guid companyId) =>
        api.GetAsync<List<InvoiceSummaryDto>>(Invoices(companyId));

    public Task<ApiResult<InvoiceDto>> GetInvoiceAsync(Guid companyId, Guid invoiceId) =>
        api.GetAsync<InvoiceDto>($"{Invoices(companyId)}/{invoiceId}");

    public Task<ApiResult<InvoiceDto>> AddInvoiceAsync(Guid companyId, SaveInvoiceRequest request) =>
        api.SendAsync<InvoiceDto>(HttpMethod.Post, Invoices(companyId), request);

    public Task<ApiResult<InvoiceDto>> UpdateInvoiceAsync(Guid companyId, Guid invoiceId, SaveInvoiceRequest request) =>
        api.SendAsync<InvoiceDto>(HttpMethod.Put, $"{Invoices(companyId)}/{invoiceId}", request);

    public Task<ApiResult<bool>> VoidInvoiceAsync(Guid companyId, Guid invoiceId) =>
        api.SendAsync<bool>(HttpMethod.Delete, $"{Invoices(companyId)}/{invoiceId}", null);

    public Task<ApiResult<List<ProductDto>>> GetProductsAsync(Guid companyId) =>
        api.GetAsync<List<ProductDto>>(Products(companyId));

    public Task<ApiResult<ProductDto>> AddProductAsync(Guid companyId, SaveProductRequest request) =>
        api.SendAsync<ProductDto>(HttpMethod.Post, Products(companyId), request with { Id = request.Id ?? Guid.CreateVersion7() });

    public Task<ApiResult<ProductDto>> UpdateProductAsync(Guid companyId, Guid productId, SaveProductRequest request) =>
        api.SendAsync<ProductDto>(HttpMethod.Put, $"{Products(companyId)}/{productId}", request);

    public Task<ApiResult<bool>> DeleteProductAsync(Guid companyId, Guid productId) =>
        api.SendAsync<bool>(HttpMethod.Delete, $"{Products(companyId)}/{productId}", null);
}
