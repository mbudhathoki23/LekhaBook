using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Stock on a phone and on the server (D70, D71).</summary>
public sealed partial class DeviceSyncTests
{
    private static SaveInvoiceRequest Goods(Phone phone, string kind, int daysAgo, Guid product, decimal quantity, decimal rate) =>
        InvoiceChanges.WithTotals(new SaveInvoiceRequest(Guid.CreateVersion7(), kind, Today.AddDays(-daysAgo), phone.Party,
            [new("Goods", quantity, rate, "kg", ProductId: product)], null!));

    private static readonly JsonSerializerOptions Plain = new() { Converters = { new PlainDecimal() } };

    private static string Json(object? value) => JsonSerializer.Serialize(value, Plain);

    /// <summary>PostgreSQL returns 2.500 where SQLite returns 2.5.</summary>
    private sealed class PlainDecimal : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDecimal();

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("0.####", CultureInfo.InvariantCulture));
    }

    [PostgresFact]
    public async Task Stock_kept_offline_is_the_same_on_the_server_and_on_another_phone()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var added = await phone.Invoices.AddProductAsync(phone.CompanyId, new SaveProductRequest("Rice", "kg", 60,
            TrackStock: true, OpeningQuantity: 2.5m, OpeningRate: 40, OpeningAsOf: Today.AddDays(-9)));
        Assert.True(added.Ok, added.Error);
        var rice = added.Value!.Id;
        await SaveAsync(phone, Goods(phone, "SalesInvoice", 8, rice, 4, 60)); // more than there is
        await SaveAsync(phone, Goods(phone, "PurchaseBill", 5, rice, 10, 33.33m));
        await SaveAsync(phone, Goods(phone, "PurchaseBill", 5, rice, 3, 45));
        await SaveAsync(phone, Goods(phone, "SalesInvoice", 2, rice, 7.125m, 60));
        var voided = await SaveAsync(phone, Goods(phone, "SalesInvoice", 1, rice, 1, 60));
        Assert.True((await phone.Invoices.VoidInvoiceAsync(phone.CompanyId, voided.Summary.Id)).Ok);
        var offline = (await phone.Stock.GetSummaryAsync(phone.CompanyId, null, null)).Value!;
        Assert.Equal(2.5m - 4 + 10 + 3 - 7.125m, Assert.Single(offline).BalanceQuantity);

        await phone.SyncAsync();
        await using var other = await Phone.SignedInAsync(api, phone.User, phone.CompanyId);

        foreach (var device in new[] { phone, other })
        {
            Assert.Equal(Json(await phone.ServerGetAsync<List<StockSummaryRowDto>>("stock/summary")),
                Json((await device.Stock.GetSummaryAsync(phone.CompanyId, null, null)).Value));
            Assert.Equal(Json(await phone.ServerGetAsync<StockLedgerDto>($"stock/products/{rice}")),
                Json((await device.Stock.GetLedgerAsync(phone.CompanyId, rice, null, null)).Value));
            Assert.Equal(Json(await phone.ServerGetAsync<StockValuationDto>("stock/valuation")),
                Json((await device.Stock.GetValuationAsync(phone.CompanyId, null)).Value));
        }

        Assert.Equal(offline[0].BalanceValue, (await phone.Stock.GetValuationAsync(phone.CompanyId, null)).Value!.Products[0].Value);
        Assert.True((await other.Stock.IsOnDocumentsAsync(phone.CompanyId, rice)).Value);
    }

    [PostgresFact]
    public async Task A_sale_waits_for_its_new_product_instead_of_losing_the_link()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var rice = (await phone.Invoices.AddProductAsync(phone.CompanyId, new SaveProductRequest("Rice", "kg", TrackStock: true))).Value!.Id;
        await SaveAsync(phone, Goods(phone, "PurchaseBill", 0, rice, 2, 50));
        await SaveAsync(phone, Sale(phone.Party, 10));
        await using var db = phone.Databases.CreateDbContext();
        var product = await db.Outbox.SingleAsync(o => o.EntityId == rice);
        var good = product.PayloadJson;
        product.PayloadJson = good.Replace("Rice", ""); // the server refuses it
        await db.SaveChangesAsync();

        await phone.SyncAsync();
        Assert.Empty(await phone.ServerGetAsync<List<ProductDto>>("products"));
        Assert.Equal("SalesInvoice", Assert.Single(await phone.ServerGetAsync<List<InvoiceSummaryDto>>("invoices")).Kind);
        var waiting = await db.Outbox.AsNoTracking().SingleAsync(o => o.EntityId != rice);
        Assert.Contains("new product on this document was not accepted", waiting.LastError);

        await db.Outbox.Where(o => o.EntityId == rice).ExecuteUpdateAsync(s => s.SetProperty(o => o.PayloadJson, good));
        await phone.SyncAsync();
        Assert.Equal(100m, Assert.Single(await phone.ServerGetAsync<List<StockSummaryRowDto>>("stock/summary")).BalanceValue);
        Assert.Equal(0, await db.Outbox.CountAsync());
    }

    [PostgresFact]
    public async Task A_product_deleted_offline_stays_when_it_was_sold_meanwhile()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        var rice = (await phone.Invoices.AddProductAsync(phone.CompanyId, new SaveProductRequest("Rice", "kg", TrackStock: true))).Value!.Id;
        await phone.SyncAsync();
        phone.GoOffline();
        Assert.True((await phone.Invoices.DeleteProductAsync(phone.CompanyId, rice)).Ok);
        (await phone.Server.PostAsJsonAsync($"/api/companies/{phone.CompanyId}/invoices", Goods(phone, "PurchaseBill", 0, rice, 2, 50))).EnsureSuccessStatusCode();

        await phone.SyncAsync();

        await using var db = phone.Databases.CreateDbContext();
        Assert.Contains("can't be deleted", (await db.Outbox.SingleAsync()).LastError);
        Assert.Equal(100m, Assert.Single(await phone.ServerGetAsync<List<StockSummaryRowDto>>("stock/summary")).BalanceValue);
        Assert.Equal(100m, Assert.Single((await phone.Stock.GetSummaryAsync(phone.CompanyId, null, null)).Value!).BalanceValue);
    }
}
