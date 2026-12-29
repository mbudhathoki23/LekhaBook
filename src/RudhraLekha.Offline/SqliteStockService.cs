using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>
/// The stock reports from the device's own books, with the same query and calculation as the server (D71). They run on
/// another thread: SQLite reads don't really wait asynchronously, and years of documents would freeze the screen.
/// </summary>
public sealed class SqliteStockService(LocalBooksStore store, ISessionService session, TimeProvider? clock = null) : IStockService
{
    private readonly DeviceRules _rules = new(session, store, clock ?? TimeProvider.System);

    public Task<ApiResult<List<StockSummaryRowDto>>> GetSummaryAsync(Guid companyId, DateOnly? from, DateOnly? to) =>
        ReportAsync<List<StockSummaryRowDto>>(companyId, async () =>
            StockReports.Summary(await store.GetStockAsync(companyId, to, withDocuments: false), new ReportRange(from, to)));

    public Task<ApiResult<StockLedgerDto>> GetLedgerAsync(Guid companyId, Guid productId, DateOnly? from, DateOnly? to) =>
        ReportAsync<StockLedgerDto>(companyId, async () =>
            StockReports.Ledger(await store.GetStockAsync(companyId, to, productId), productId, new ReportRange(from, to)));

    public Task<ApiResult<StockValuationDto>> GetValuationAsync(Guid companyId, DateOnly? asOf) =>
        ReportAsync<StockValuationDto>(companyId, async () =>
            StockReports.Valuation(await store.GetStockAsync(companyId, asOf), asOf));

    public async Task<ApiResult<bool>> IsOnDocumentsAsync(Guid companyId, Guid productId) =>
        _rules.Has(companyId, Permission.ProductsView, "You don't have permission to view products.") is { } denied
            ? new(false, denied, 403)
            : new(await store.IsProductOnDocumentsAsync(companyId, productId), null, 200);

    private async Task<ApiResult<T>> ReportAsync<T>(Guid companyId, Func<Task<T?>> read)
        where T : class
    {
        if (StockRules.ReportPermissions.Select(p => _rules.Has(companyId, p, "You don't have permission to view stock reports."))
            .FirstOrDefault(refusal => refusal is not null) is { } denied)
        {
            return new(null, denied, 403);
        }

        return await Task.Run(read) is { } report ? new(report, null, 200) : new(null, "That product's stock isn't tracked.", 404);
    }
}
