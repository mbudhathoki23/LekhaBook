using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

public sealed class StockApi(RudhraLekhaApi api) : IStockService
{
    private static string Stock(Guid companyId) => $"/api/companies/{companyId}/stock";

    public Task<ApiResult<List<StockSummaryRowDto>>> GetSummaryAsync(Guid companyId, DateOnly? from, DateOnly? to) =>
        api.GetAsync<List<StockSummaryRowDto>>($"{Stock(companyId)}/summary{Query(("from", from), ("to", to))}");

    public Task<ApiResult<StockLedgerDto>> GetLedgerAsync(Guid companyId, Guid productId, DateOnly? from, DateOnly? to) =>
        api.GetAsync<StockLedgerDto>($"{Stock(companyId)}/products/{productId}{Query(("from", from), ("to", to))}");

    public Task<ApiResult<StockValuationDto>> GetValuationAsync(Guid companyId, DateOnly? asOf) =>
        api.GetAsync<StockValuationDto>($"{Stock(companyId)}/valuation{Query(("asOf", asOf))}");

    public Task<ApiResult<bool>> IsOnDocumentsAsync(Guid companyId, Guid productId) =>
        api.GetAsync<bool>($"/api/companies/{companyId}/products/{productId}/on-documents");

    private static string Query(params (string Name, DateOnly? Date)[] dates)
    {
        var given = dates.Where(d => d.Date is not null).Select(d => $"{d.Name}={d.Date:yyyy'-'MM'-'dd}").ToList();
        return given.Count == 0 ? string.Empty : "?" + string.Join('&', given);
    }
}
