using System.Text.Json;
using System.Text.Json.Nodes;
using RudhraLekha.Application;
using RudhraLekha.Contracts;

namespace RudhraLekha.Sync.Tests;

/// <summary>Stock in books kept on the device only, and in its backups (D68, D70).</summary>
public sealed partial class LocalBooksStoreTests
{
    private async Task<(Guid Company, Guid Product)> StockedShopAsync()
    {
        var (company, party) = await ShopAsync();
        var product = await _store.AddProductAsync(company, new("Rice", "bag", 150, 100, TrackStock: true, OpeningQuantity: 10,
            OpeningRate: 100, OpeningAsOf: LocalToday.AddDays(-3)), _userId, false);
        Assert.True(product.Ok, product.Error);
        await SaveDocAsync(company, Doc("PurchaseBill", party, 110, 13, product: product.Value!.Id));
        await SaveDocAsync(company, Doc("PurchaseBill", party, 90, product: product.Value.Id));
        await SaveDocAsync(company, Doc("SalesInvoice", party, 150, 13, product: product.Value.Id));
        return (company, product.Value.Id);
    }

    private async Task<StockValuationDto> ValuationAsync(Guid company) => StockReports.Valuation(await _store.GetStockAsync(company, null), null);

    [Fact]
    public async Task A_backup_brings_the_stock_back_with_the_same_layers()
    {
        var (company, product) = await StockedShopAsync();
        var before = Assert.Single((await ValuationAsync(company)).Products);
        Assert.Equal((11m, 1100m), (before.Quantity, before.Value));

        var restored = await _store.ImportCompanyBackupJsonAsync((await _store.ExportCompanyBackupJsonAsync(company)).Value!, _userId);

        Assert.True(restored.Ok, restored.Error);
        var after = Assert.Single((await ValuationAsync(restored.Value!.CompanyId)).Products);
        Assert.NotEqual(product, after.ProductId);
        Assert.Equal(before.Layers.Select(l => (l.Date, l.Number, l.Quantity, l.Value)), after.Layers.Select(l => (l.Date, l.Number, l.Quantity, l.Value)));
        Assert.Equal(LocalToday.AddDays(-3), Assert.Single((await _store.GetProductsAsync(restored.Value.CompanyId)).Value!).OpeningAsOf);
    }

    [Fact]
    public async Task A_backup_from_before_stock_is_restored_without_it()
    {
        var (company, _) = await StockedShopAsync();
        var backup = JsonNode.Parse((await _store.ExportCompanyBackupJsonAsync(company)).Value!)!;
        var products = backup.AsObject().Single(p => p.Key.Equals("products", StringComparison.OrdinalIgnoreCase)).Value!.AsArray();
        foreach (var field in products[0]!.AsObject().Select(p => p.Key).Where(k => k.StartsWith("opening", StringComparison.OrdinalIgnoreCase)
            || k.Equals("trackStock", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            products[0]!.AsObject().Remove(field);
        }

        var restored = await _store.ImportCompanyBackupJsonAsync(backup.ToJsonString(), _userId);

        Assert.True(restored.Ok, restored.Error);
        Assert.False(Assert.Single((await _store.GetProductsAsync(restored.Value!.CompanyId)).Value!).TrackStock);
        Assert.False((await ValuationAsync(restored.Value.CompanyId)).HasTrackedProducts);
    }

    [Fact]
    public async Task On_the_device_too_a_product_in_use_is_kept_and_an_older_request_leaves_its_stock_alone()
    {
        var (company, product) = await StockedShopAsync();

        Assert.Equal(409, (await _store.DeleteProductAsync(company, product, _userId, false)).StatusCode);
        Assert.False((await _store.AddProductAsync(company, new("Oil", TrackStock: true, OpeningAsOf: LocalToday.AddDays(1)), _userId, false)).Ok);
        var renamed = await _store.UpdateProductAsync(company, product, new("Rice 25 kg", "bag"), _userId, false);
        Assert.Equal((true, 10m, 100m), (renamed.Value!.TrackStock, renamed.Value.OpeningQuantity, renamed.Value.OpeningRate));
    }
}
