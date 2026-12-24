using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>Documents and products from the device database, with changes queued for the server.</summary>
public sealed class SqliteInvoiceService(
    LocalBooksStore store, ISessionService session, ISyncService sync, TimeProvider? clock = null) : IInvoiceService
{
    private readonly DeviceRules _rules = new(session, store, clock ?? TimeProvider.System);

    private readonly DeviceWrites _writes = new(session, sync);

    public async Task<ApiResult<List<InvoiceSummaryDto>>> GetInvoicesAsync(Guid companyId) =>
        (await store.GetInvoicesAsync(companyId, _rules.VisibleInvoiceKinds(companyId))).ToApi();

    public async Task<ApiResult<InvoiceDto>> GetInvoiceAsync(Guid companyId, Guid invoiceId) =>
        (await store.GetInvoiceAsync(companyId, invoiceId, _rules.VisibleInvoiceKinds(companyId))).ToApi();

    public Task<ApiResult<InvoiceDto>> AddInvoiceAsync(Guid companyId, SaveInvoiceRequest request) =>
        _writes.SaveAsync(() => _rules.AddInvoiceAsync(companyId, request),
            (user, queue) => store.AddInvoiceAsync(companyId, request, user, queue));

    public Task<ApiResult<InvoiceDto>> UpdateInvoiceAsync(Guid companyId, Guid invoiceId, SaveInvoiceRequest request) =>
        _writes.SaveAsync(() => _rules.ChangeInvoiceAsync(companyId, invoiceId, EntryAction.Edit, request.Date),
            (user, queue) => store.UpdateInvoiceAsync(companyId, invoiceId, request, user, queue));

    public Task<ApiResult<bool>> VoidInvoiceAsync(Guid companyId, Guid invoiceId) =>
        _writes.SaveAsync(() => _rules.ChangeInvoiceAsync(companyId, invoiceId, EntryAction.Delete),
            (user, queue) => store.VoidInvoiceAsync(companyId, invoiceId, user, queue));

    public async Task<ApiResult<List<ProductDto>>> GetProductsAsync(Guid companyId) =>
        _rules.Has(companyId, Permission.ProductsView, "You don't have permission to view products.") is { } denied
            ? new(null, denied, 403)
            : (await store.GetProductsAsync(companyId)).ToApi();

    public Task<ApiResult<ProductDto>> AddProductAsync(Guid companyId, SaveProductRequest request) =>
        _writes.SaveAsync(_rules.Has(companyId, Permission.ProductsCreate, "You don't have permission to add products."),
            (user, queue) => store.AddProductAsync(companyId, request, user, queue));

    public Task<ApiResult<ProductDto>> UpdateProductAsync(Guid companyId, Guid productId, SaveProductRequest request) =>
        _writes.SaveAsync(_rules.Has(companyId, Permission.ProductsEdit, "You don't have permission to edit products."),
            (user, queue) => store.UpdateProductAsync(companyId, productId, request, user, queue));

    public Task<ApiResult<bool>> DeleteProductAsync(Guid companyId, Guid productId) =>
        _writes.SaveAsync(_rules.Has(companyId, Permission.ProductsDelete, "You don't have permission to delete products."),
            (user, queue) => store.DeleteProductAsync(companyId, productId, user, queue));
}
