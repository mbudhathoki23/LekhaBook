using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Product stock and its reports through the API (D68–D71).</summary>
public sealed class StockTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    private static DateOnly Today => CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);

    private static SaveProductRequest Rice => new("Rice", "bag", 150, 100, Id: Guid.CreateVersion7(),
        TrackStock: true, OpeningQuantity: 10, OpeningRate: 100);

    [PostgresFact]
    public async Task The_balance_follows_every_change_to_a_document()
    {
        var shop = await OpenAsync();
        var rice = await shop.AddAsync(Rice);
        await shop.SaveAsync(shop.Bill(5, new InvoiceLineRequest("Rice", 20, 110, "bag", ProductId: rice)));
        var sale = await shop.SaveAsync(shop.Sale(3, new InvoiceLineRequest("Rice", 15, 150, "bag", ProductId: rice)));
        Assert.Equal((10m, 1000m, 20m, 2200m, 15m, 1550m, 15m, 1650m), Figures(await shop.RowAsync(rice)));

        // The day before the sale, and a period that begins with it.
        Assert.Equal((30m, 3200m), Balance(await shop.RowAsync(rice, to: Today.AddDays(-4))));
        Assert.Equal((30m, 3200m, 0m, 0m, 15m, 1550m, 15m, 1650m), Figures(await shop.RowAsync(rice, from: Today.AddDays(-3))));

        // Edited, joined by an older purchase, and voided.
        await shop.PutAsync(sale.Summary.Id, shop.Sale(3, new InvoiceLineRequest("Rice", 12, 150, "bag", ProductId: rice)));
        Assert.Equal((18m, 1980m), Balance(await shop.RowAsync(rice)));
        await shop.SaveAsync(shop.Bill(9, new InvoiceLineRequest("Rice", 5, 90, "bag", ProductId: rice)));
        Assert.Equal((23m, 2470m), Balance(await shop.RowAsync(rice))); // 10 @ 100 and 2 @ 90 are gone
        Assert.Equal(HttpStatusCode.NoContent, (await shop.Http.DeleteAsync($"{shop.Url}/invoices/{sale.Summary.Id}")).StatusCode);
        Assert.Equal((35m, 3650m), Balance(await shop.RowAsync(rice)));

        // Lines without the product, and products without stock, move nothing.
        var transport = await shop.AddAsync(new("Transport", Id: Guid.CreateVersion7()));
        await shop.SaveAsync(shop.Sale(1, new InvoiceLineRequest("Rice", 1, 150), new("Transport", 1, 50, ProductId: transport)));
        Assert.Equal((35m, 3650m), Balance(Assert.Single(await shop.GetAsync<List<StockSummaryRowDto>>("stock/summary"))));
        Assert.Equal(HttpStatusCode.NotFound, (await shop.Http.GetAsync($"{shop.Url}/stock/products/{transport}")).StatusCode);
    }

    [PostgresFact]
    public async Task A_proforma_moves_stock_only_once_it_is_converted()
    {
        var shop = await OpenAsync();
        var rice = await shop.AddAsync(Rice);
        var line = new InvoiceLineRequest("Rice", 4, 150, "bag", ProductId: rice);
        var proforma = await shop.SaveAsync(shop.Document("SalesProforma", 0, line));
        Assert.Equal((10m, 1000m), Balance(await shop.RowAsync(rice)));
        Assert.False(await shop.GetAsync<bool>($"products/{rice}/on-documents"));

        await shop.SaveAsync(shop.Sale(0, line) with { SourceInvoiceId = proforma.Summary.Id });

        Assert.Equal((6m, 600m), Balance(await shop.RowAsync(rice)));
        Assert.True(await shop.GetAsync<bool>($"products/{rice}/on-documents"));
    }

    [PostgresFact]
    public async Task The_three_reports_agree_and_name_their_documents()
    {
        var shop = await OpenAsync();
        var rice = await shop.AddAsync(Rice with { OpeningAsOf = Today.AddDays(-6) });
        var oil = await shop.AddAsync(new("Oil", "tin", Id: Guid.CreateVersion7(), TrackStock: true));
        await shop.SaveAsync(shop.Bill(8, new InvoiceLineRequest("Rice", 99, 1, "bag", ProductId: rice))); // before the stock was counted
        var early = await shop.SaveAsync(shop.Sale(5, new InvoiceLineRequest("Oil", 5, 80, "tin", ProductId: oil)));
        var bill = await shop.SaveAsync(shop.Bill(2, new InvoiceLineRequest("Oil", 8, 50, "box", ProductId: oil), new("Rice", 1, 120, "bag", ProductId: rice)));

        var summary = await shop.GetAsync<List<StockSummaryRowDto>>("stock/summary");
        Assert.Equal(["Oil", "Rice"], summary.Select(r => r.Name));
        Assert.Equal((0m, 0m, 8m, 400m, 5m, 250m, 3m, 150m), Figures(summary[0]));
        Assert.True(summary[0].OtherUnits);
        Assert.False(summary[1].OtherUnits);

        var ledger = await shop.GetAsync<StockLedgerDto>($"stock/products/{oil}");
        Assert.Equal([("Sale", early.Summary.Number, -5m, 0m), ("Purchase", bill.Summary.Number, 3m, 400m), ("EarlierSale", bill.Summary.Number, 3m, 150m)],
            ledger.Lines.Select(l => (l.Kind, l.Number, l.BalanceQuantity, l.BalanceValue)));
        Assert.Equal("Customer", ledger.Lines[0].PartyName);
        Assert.Equal(5m, ledger.Lines[0].Uncosted);
        Assert.Equal(1, (await shop.GetAsync<StockLedgerDto>($"stock/products/{rice}")).IgnoredDocuments);

        var valuation = await shop.GetAsync<StockValuationDto>("stock/valuation");
        Assert.Equal(summary.Sum(r => r.BalanceValue), valuation.Products.Sum(p => p.Value));
        Assert.Equal([(null, 10m, 1000m), (bill.Summary.Number, 1m, 120m)], valuation.Products[1].Layers.Select(l => (l.Number, l.Quantity, l.Value)));

        var oversold = await shop.GetAsync<StockValuationDto>($"stock/valuation?asOf={Today.AddDays(-5):yyyy-MM-dd}");
        Assert.Equal((-5m, 0m, 5m), (oversold.Products[0].Quantity, oversold.Products[0].Value, oversold.Products[0].Uncosted));
        Assert.Empty(oversold.Products[0].Layers);
    }

    [PostgresFact]
    public async Task The_purchase_value_is_the_purchases_ledger()
    {
        var shop = await OpenAsync();
        var rice = await shop.AddAsync(Rice);
        var oil = await shop.AddAsync(new("Oil", Id: Guid.CreateVersion7(), TrackStock: true));
        InvoiceLineRequest[] lines =
        [
            new("Rice", 7, 33.33m, "bag", "Percent", 7, true, 13, rice), new("Oil", 1.5m, 19.99m, null, "Amount", 3, true, 13, oil),
            new("Rice", 3, 41.17m, "bag", ProductId: rice),
        ];
        SaveInvoiceRequest Discounted(int daysAgo) =>
            InvoiceChanges.WithTotals(shop.Bill(daysAgo, lines) with { DiscountType = "Percent", DiscountValue = 3 });

        await shop.SaveAsync(Discounted(4)); // VAT is part of the cost
        (await shop.Http.PutAsJsonAsync($"{shop.Url}/tax", new UpdateTaxRequest(true, 13, "600000001"))).EnsureSuccessStatusCode();
        await shop.SaveAsync(Discounted(2)); // VAT is claimed

        var posted = (await shop.GetAsync<List<TransactionDto>>("transactions")).Where(t => t.Type == "Purchase").ToList();
        Assert.Equal(2, posted.Count);
        Assert.True(posted[0].Amount != posted[1].Amount);
        Assert.Equal(posted.Sum(t => t.Amount), (await shop.GetAsync<List<StockSummaryRowDto>>("stock/summary")).Sum(r => r.PurchaseValue));
    }

    [PostgresFact]
    public async Task A_product_with_stock_is_kept_and_its_opening_is_checked()
    {
        var shop = await OpenAsync();
        var rice = await shop.AddAsync(Rice);
        Assert.Equal(HttpStatusCode.Conflict, (await shop.Http.DeleteAsync($"{shop.Url}/products/{rice}")).StatusCode);
        (await shop.Http.PutAsJsonAsync($"{shop.Url}/products/{rice}", Rice with { OpeningQuantity = 0 })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await shop.Http.DeleteAsync($"{shop.Url}/products/{rice}")).StatusCode);
        Assert.Empty(await shop.GetAsync<List<StockSummaryRowDto>>("stock/summary"));

        SaveProductRequest[] wrong =
        [
            Rice with { OpeningQuantity = 10_000_000_000_000_000_000_000_000_000m },
            Rice with { OpeningQuantity = -1 }, Rice with { OpeningQuantity = 1.2345m }, Rice with { OpeningRate = -1 },
            Rice with { OpeningQuantity = 999_999_999, OpeningRate = 999_999 }, Rice with { OpeningAsOf = Today.AddDays(1) },
        ];
        foreach (var request in wrong)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await shop.Http.PostAsJsonAsync($"{shop.Url}/products", request)).StatusCode);
        }
    }

    [PostgresFact]
    public async Task An_older_app_keeps_the_opening_stock_and_is_told_to_update()
    {
        var shop = await OpenAsync();
        var plain = await shop.AddAsync(new("Plain", Id: Guid.CreateVersion7()));
        var pull = $"{shop.Url}/sync/pull?since=0&schema=";
        Assert.Equal(HttpStatusCode.OK, (await shop.Http.GetAsync(pull + 2)).StatusCode);

        var rice = await shop.AddAsync(Rice with { OpeningAsOf = Today });
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await shop.Http.GetAsync(pull + 2)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await shop.Http.GetAsync(pull + SyncProtocol.Schema)).StatusCode);

        // What an app from before stock sends, online and from its queue.
        object old = new { Name = "Rice 25 kg", Unit = "bag", SaleRate = 160m, PurchaseRate = 100m, Taxable = true, IsActive = true };
        (await shop.Http.PutAsJsonAsync($"{shop.Url}/products/{rice}", old)).EnsureSuccessStatusCode();
        await shop.PushAsync(new(SyncEntityType.Product, SyncOperation.Update, JsonSerializer.Serialize(new { Id = rice, Product = old }), "old-app"));

        var saved = (await shop.GetAsync<List<ProductDto>>("products")).Single(p => p.Id == rice);
        Assert.Equal(("Rice 25 kg", true, 10m, 100m, (DateOnly?)Today),
            (saved.Name, saved.TrackStock, saved.OpeningQuantity, saved.OpeningRate, saved.OpeningAsOf));

        (await shop.Http.PutAsJsonAsync($"{shop.Url}/products/{rice}", Rice)).EnsureSuccessStatusCode();
        Assert.Null((await shop.GetAsync<List<ProductDto>>("products")).Single(p => p.Id == rice).OpeningAsOf);
        Assert.NotEqual(plain, rice);
    }

    [PostgresFact]
    public async Task An_edit_made_before_the_stock_was_downloaded_does_not_erase_it()
    {
        var shop = await OpenAsync();
        var plain = new SaveProductRequest("Rice", "bag", Id: Guid.CreateVersion7());
        var created = await shop.PushAsync(new(SyncEntityType.Product, SyncOperation.Create, JsonSerializer.Serialize(plain), "new"));
        (await shop.Http.PutAsJsonAsync($"{shop.Url}/products/{plain.Id}", Rice)).EnsureSuccessStatusCode();
        PushItem Edit(string name, long version) => new(SyncEntityType.Product, SyncOperation.Update,
            JsonSerializer.Serialize(new SyncProductUpdatePayload(plain.Id!.Value, plain with { Name = name, TrackStock = false })), name, version);

        var late = await shop.PushAsync(Edit("Rice 25 kg", created.Version!.Value));
        var kept = await shop.RowAsync(plain.Id!.Value);
        Assert.Equal(("Rice 25 kg", 10m), (kept.Name, kept.BalanceQuantity));

        await shop.PushAsync(Edit("Service", late.Version!.Value)); // on purpose: this one had seen it
        Assert.Empty(await shop.GetAsync<List<StockSummaryRowDto>>("stock/summary"));
    }

    [PostgresFact]
    public async Task Linking_a_line_to_another_product_is_a_change_but_a_link_nobody_knows_is_not()
    {
        var shop = await OpenAsync();
        var (rice, oil) = (await shop.AddAsync(Rice), await shop.AddAsync(Rice with { Name = "Oil", Id = Guid.CreateVersion7() }));
        var request = shop.Sale(0, new InvoiceLineRequest("Goods", 2, 150, "bag", ProductId: rice));
        var created = await shop.PushAsync(Create(request));

        var moved = request with { Lines = [request.Lines[0] with { ProductId = oil }] };
        var pushed = await shop.PushAsync(Update(moved, created.Version!.Value));
        Assert.True(pushed.Version > created.Version);
        Assert.Equal((10m, 8m), ((await shop.RowAsync(rice)).BalanceQuantity, (await shop.RowAsync(oil)).BalanceQuantity));

        // Sent twice, as when a reply is lost. The server cleared the unknown link the first time.
        var unknown = shop.Sale(0, new InvoiceLineRequest("Goods", 1, 10, ProductId: Guid.CreateVersion7()));
        var first = await shop.PushAsync(Create(unknown));
        Assert.Equal(first.Version, (await shop.PushAsync(Create(unknown))).Version);
        var edited = InvoiceChanges.WithTotals(unknown with { Lines = [unknown.Lines[0] with { Rate = 11 }] });
        var saved = await shop.PushAsync(Update(edited, first.Version!.Value));
        Assert.Equal(saved.Version, (await shop.PushAsync(Update(edited, first.Version!.Value))).Version);

        static PushItem Create(SaveInvoiceRequest r) => new(SyncEntityType.Invoice, SyncOperation.Create, JsonSerializer.Serialize(r), Guid.NewGuid().ToString());
        static PushItem Update(SaveInvoiceRequest r, long version) => new(SyncEntityType.Invoice, SyncOperation.Update,
            JsonSerializer.Serialize(new SyncInvoiceUpdatePayload(r.Id, r)), Guid.NewGuid().ToString(), version);
    }

    [PostgresFact]
    public async Task Stock_reports_need_every_right_and_stay_inside_the_company()
    {
        var shop = await OpenAsync();
        var rice = await shop.AddAsync(Rice);
        string[] reports = ["stock/summary", "stock/valuation", $"stock/products/{rice}"];
        var staff = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(shop.Owner, shop.CompanyId, staff, "EntryPerson", [.. StockRules.ReportPermissions]);
        foreach (var report in reports) Assert.Equal(HttpStatusCode.OK, (await staff.Http.GetAsync($"{shop.Url}/{report}")).StatusCode);
        foreach (var missing in StockRules.ReportPermissions)
        {
            (await shop.Http.PutAsJsonAsync($"{shop.Url}/members/{member.MemberId}",
                new UpdateMemberRequest("EntryPerson", [.. StockRules.ReportPermissions.Where(p => p != missing)]))).EnsureSuccessStatusCode();
            foreach (var report in reports) Assert.Equal(HttpStatusCode.Forbidden, (await staff.Http.GetAsync($"{shop.Url}/{report}")).StatusCode);
        }

        var other = await OpenAsync();
        Assert.Empty(await other.GetAsync<List<StockSummaryRowDto>>("stock/summary"));
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.GetAsync($"{other.Url}/stock/products/{rice}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Http.GetAsync($"{shop.Url}/stock/summary")).StatusCode);
        // Their line can't move our product.
        await other.SaveAsync(other.Sale(0, new InvoiceLineRequest("Rice", 5, 10, ProductId: rice)));
        Assert.Equal((10m, 1000m), Balance(await shop.RowAsync(rice)));
    }

    private static (decimal, decimal) Balance(StockSummaryRowDto r) => (r.BalanceQuantity, r.BalanceValue);

    private static (decimal, decimal, decimal, decimal, decimal, decimal, decimal, decimal) Figures(StockSummaryRowDto r) =>
        (r.OpeningQuantity, r.OpeningValue, r.PurchaseQuantity, r.PurchaseValue, r.SaleQuantity, r.SaleCost, r.BalanceQuantity, r.BalanceValue);

    private async Task<Shop> OpenAsync()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var (customer, supplier) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var url = $"/api/companies/{companyId}";
        (await owner.Http.PostAsJsonAsync($"{url}/parties", new SavePartyRequest("Customer", "Customer", Id: customer))).EnsureSuccessStatusCode();
        (await owner.Http.PostAsJsonAsync($"{url}/parties", new SavePartyRequest("Supplier", "Supplier", Id: supplier))).EnsureSuccessStatusCode();
        return new(owner, companyId, url, customer, supplier);
    }

    private sealed record Shop(ApiFixture.UserClient Owner, Guid CompanyId, string Url, Guid Customer, Guid Supplier)
    {
        public HttpClient Http => Owner.Http;

        public SaveInvoiceRequest Sale(int daysAgo, params InvoiceLineRequest[] lines) => Document("SalesInvoice", daysAgo, lines);

        public SaveInvoiceRequest Bill(int daysAgo, params InvoiceLineRequest[] lines) => Document("PurchaseBill", daysAgo, lines);

        public SaveInvoiceRequest Document(string kind, int daysAgo, params InvoiceLineRequest[] lines) => InvoiceChanges.WithTotals(new(
            Guid.CreateVersion7(), kind, Today.AddDays(-daysAgo), kind.StartsWith("Sales") ? Customer : Supplier, lines, null!));

        public async Task<T> GetAsync<T>(string path) => (await Http.GetFromJsonAsync<T>($"{Url}/{path}"))!;

        public async Task<Guid> AddAsync(SaveProductRequest request)
        {
            var response = await Http.PostAsJsonAsync($"{Url}/products", request);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return request.Id!.Value;
        }

        public async Task<InvoiceDto> SaveAsync(SaveInvoiceRequest request) => await ReadAsync(await Http.PostAsJsonAsync($"{Url}/invoices", request));

        public async Task PutAsync(Guid id, SaveInvoiceRequest request) => await ReadAsync(await Http.PutAsJsonAsync($"{Url}/invoices/{id}", request));

        public async Task<StockSummaryRowDto> RowAsync(Guid product, DateOnly? from = null, DateOnly? to = null) =>
            (await GetAsync<List<StockSummaryRowDto>>($"stock/summary?from={from ?? Today.AddYears(-1):yyyy-MM-dd}&to={to ?? Today:yyyy-MM-dd}")).Single(r => r.ProductId == product);

        public async Task<PushItemResult> PushAsync(PushItem item)
        {
            var response = await Http.PostAsJsonAsync($"{Url}/sync/push", new PushRequest([item]));
            var result = Assert.Single((await response.Content.ReadFromJsonAsync<PushResponse>())!.Results);
            Assert.True(result.Ok, result.Error);
            return result;
        }

        private static async Task<InvoiceDto> ReadAsync(HttpResponseMessage response)
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<InvoiceDto>())!;
        }
    }
}
