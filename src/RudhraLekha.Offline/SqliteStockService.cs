using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>The stock reports from the device's own books, with the same query and calculation as the server (D71).</summary>
public sealed class SqliteStockService(LocalBooksStore store, ISessionService session, TimeProvider? clock = null) : IStockService
{
    private const string Denied = "You don't have permission to view stock reports.";

    private readonly DeviceRules _rules = new(session, store, clock ?? TimeProvider.System);

    public async Task<ApiResult<List<StockSummaryRowDto>>> GetSummaryAsync(Guid companyId, DateOnly? from, DateOnly? to) =>
        Refusal(companyId) is { } denied
            ? new(null, denied, 403)
            : new(StockReports.Summary(await store.GetStockAsync(companyId, to), new ReportRange(from, to)), null, 200);

    public async Task<ApiResult<StockLedgerDto>> GetLedgerAsync(Guid companyId, Guid productId, DateOnly? from, DateOnly? to)
    {
        if (Refusal(companyId) is { } denied) return new(null, denied, 403);
        var ledger = StockReports.Ledger(await store.GetStockAsync(companyId, to, productId), productId, new ReportRange(from, to));
        return ledger is null ? new(null, "That product's stock isn't tracked.", 404) : new(ledger, null, 200);
    }

    public async Task<ApiResult<StockValuationDto>> GetValuationAsync(Guid companyId, DateOnly? asOf) =>
        Refusal(companyId) is { } denied
            ? new(null, denied, 403)
            : new(StockReports.Valuation(await store.GetStockAsync(companyId, asOf), asOf), null, 200);

    public async Task<ApiResult<bool>> IsOnDocumentsAsync(Guid companyId, Guid productId) =>
        _rules.Has(companyId, Permission.ProductsView, "You don't have permission to view products.") is { } denied
            ? new(false, denied, 403)
            : new(await store.IsProductOnDocumentsAsync(companyId, productId), null, 200);

    private string? Refusal(Guid companyId) =>
        StockRules.ReportPermissions.Select(p => _rules.Has(companyId, p, Denied)).FirstOrDefault(denied => denied is not null);
}
