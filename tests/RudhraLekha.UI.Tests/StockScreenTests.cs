using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Pages.Invoices;
using RudhraLekha.UI.Pages.Products;
using RudhraLekha.UI.Pages.Reports;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

/// <summary>Opening stock on the product form, and the three stock reports (D68, D71).</summary>
public sealed class StockScreenTests : ComponentTestContext
{
    private static readonly Guid Rice = Guid.CreateVersion7();
    private readonly FakeInvoices _invoices = new();
    private readonly FakeStock _stock = new();

    public StockScreenTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(new FakeSession(calendar: "AD"), new CompanyHandler());
        Services.AddSingleton<IInvoiceService>(_invoices);
        Services.AddSingleton<IStockService>(_stock);
        Services.AddSingleton<IPrintService>(new NoPrinter());
        Services.AddSingleton<IPlatformInfo>(new Browser());
        Render<MudPopoverProvider>();
    }

    private static DateOnly Today => CompanyClock.Today("Asia/Kathmandu", TimeProvider.System);

    [Fact]
    public async Task A_new_product_keeps_stock_and_sends_its_opening()
    {
        var page = Render<ProductForm>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".opening-value")));
        await Set(page, "Name", "Rice");
        await SetNumber(page, "Opening quantity", 12.5m);
        await SetNumber(page, "Cost per unit", 80);
        Assert.Contains("Rs. 1,000.00", page.Find(".opening-value").TextContent, StringComparison.Ordinal);
        await page.Find("[data-enter-save]").ClickAsync(new());

        var sent = Assert.Single(_invoices.SavedProducts);
        Assert.Equal((true, 12.5m, 80m, null), (sent.TrackStock, sent.OpeningQuantity, sent.OpeningRate, sent.OpeningAsOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stock_of_a_product_already_on_documents_starts_today(bool used)
    {
        _stock.OnDocuments = used;
        _invoices.Products.Add(new(Rice, "Rice", "bag", 150, 100, true, true));
        var page = Render<ProductForm>(p => p.Add(f => f.ProductId, Rice));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        Assert.Empty(page.FindAll(".opening-value"));

        await page.InvokeAsync(() => page.FindComponent<MudSwitch<bool>>().Instance.ValueChanged.InvokeAsync(true));
        page.WaitForAssertion(() => Assert.Equal(used ? Today.ToDateTime(TimeOnly.MinValue) : null, page.FindComponent<DateField>().Instance.Value));
        await page.Find("[data-enter-save]").ClickAsync(new());

        Assert.Equal(used ? Today : null, Assert.Single(_invoices.SavedProducts).OpeningAsOf);
    }

    [Fact]
    public async Task What_is_wrong_in_the_hidden_opening_boxes_does_not_stop_a_save()
    {
        var page = Render<ProductForm>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".opening-value")));
        await Set(page, "Name", "Delivery");
        await SetNumber(page, "Opening quantity", -1);
        await page.InvokeAsync(() => page.FindComponent<MudSwitch<bool>>().Instance.ValueChanged.InvokeAsync(false));
        await page.Find("[data-enter-save]").ClickAsync(new());

        var sent = Assert.Single(_invoices.SavedProducts);
        Assert.Equal((false, 0m), (sent.TrackStock, sent.OpeningQuantity));
    }

    [Fact]
    public async Task A_period_that_failed_does_not_hide_the_next_one()
    {
        _stock.Summary.Add(Row("Rice", 1, 1, 0, 0, 0, 0));
        var page = Render<StockSummaryReport>();
        page.WaitForAssertion(() => Assert.Single(page.FindAll("tbody tr")));
        var header = page.FindComponent<ReportHeader>().Instance;

        _stock.FailNext = true;
        await page.InvokeAsync(() => header.PeriodChanged.InvokeAsync((PeriodPreset.Today, new ReportRange(Today, Today))));
        page.WaitForAssertion(() => Assert.Contains("Server is busy", page.Markup, StringComparison.Ordinal));
        await page.InvokeAsync(() => header.PeriodChanged.InvokeAsync((PeriodPreset.AllTime, ReportRange.All)));

        page.WaitForAssertion(() => Assert.Single(page.FindAll("tbody tr")));
    }

    [Fact]
    public void The_summary_hides_empty_products_and_marks_what_was_sold_too_early()
    {
        _stock.Summary.AddRange([Row("Rice", 10, 1000, 20, 2200, 15, 1550), Row("Oil", 0, 0, 0, 0, 5, 0) with { Uncosted = 5 },
            Row("Tea", 0, 0, 0, 0, 0, 0), Row("Dal", 1, 5, 0, 0, 0, 0) with { OtherUnits = true }]);
        var page = Render<StockSummaryReport>();

        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("tbody tr").Count));
        Assert.Contains("15 bag1,650.00", page.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("5 bag sold but not bought yet: cost not known", page.FindAll("tbody tr")[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("Check: Dal", page.Markup, StringComparison.Ordinal);
        Assert.StartsWith("reports/stock-ledger?product=", page.Find("tbody tr a").GetAttribute("href"), StringComparison.Ordinal);

        var csv = page.FindComponent<ReportHeader>().Instance.Csv!().Split("\r\n");
        Assert.Equal("\"Rice\",\"bag\",\"10\",\"1000.00\",\"20\",\"2200.00\",\"15\",\"1550.00\",\"15\",\"1650.00\"", csv[1]);
        Assert.Equal("\"Total\",\"\",\"\",\"1005.00\",\"\",\"2200.00\",\"\",\"1550.00\",\"\",\"1655.00\"", csv[4]);

        page.InvokeAsync(() => page.FindComponent<MudSwitch<bool>>().Instance.ValueChanged.InvokeAsync(false));
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll("tbody tr").Count));
    }

    [Fact]
    public async Task Only_the_period_chosen_last_is_shown()
    {
        _stock.Summary.Add(Row("Rice", 1, 1, 0, 0, 0, 0));
        var page = Render<StockSummaryReport>();
        page.WaitForAssertion(() => Assert.Single(page.FindAll("tbody tr")));
        var (slow, day) = (_stock.HoldNext(), new DateOnly(2026, 1, 1));
        var header = page.FindComponent<ReportHeader>().Instance;

        var first = page.InvokeAsync(() => header.PeriodChanged.InvokeAsync((PeriodPreset.Custom, new ReportRange(day, day))));
        await page.InvokeAsync(() => header.PeriodChanged.InvokeAsync((PeriodPreset.AllTime, ReportRange.All)));
        slow.SetResult([Row("Old", 9, 9, 0, 0, 0, 0)]);
        await first;

        Assert.Equal((null, null), (_stock.Asked.From, _stock.Asked.To));
        Assert.Contains("Rice", Assert.Single(page.FindAll("tbody tr")).TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void The_ledger_opens_the_product_and_period_of_the_link()
    {
        _invoices.Products.Add(new(Rice, "Rice", "bag", 150, 100, true, true, TrackStock: true));
        var (document, day) = (Guid.CreateVersion7(), new DateOnly(2026, 12, 1));
        _stock.Ledger = new(Row("Rice", 0, 0, 8, 400, 5, 250), day, 2,
        [
            new("Sale", day, document, "INV-1", "Buyer", 0, 5, 0, 0, 5, -5, 0),
            new("Purchase", day.AddDays(1), document, "PB-1", "Seller", 8, 0, 400, 0, 0, 3, 400),
            new("EarlierSale", day.AddDays(1), document, "PB-1", "Seller", 0, 0, 0, 250, 0, 3, 150),
        ]);
        Services.GetRequiredService<NavigationManager>().NavigateTo(StockLedgerReport.Href(Rice, new(day, null)));
        var page = Render<StockLedgerReport>();

        page.WaitForAssertion(() => Assert.Equal(5, page.FindAll("tbody tr").Count));
        Assert.Equal((Rice, day, null), (_stock.AskedProduct, _stock.Asked.From, _stock.Asked.To));
        var rows = page.FindAll("tbody tr").Select(r => r.TextContent).ToList();
        Assert.Contains("Opening stock", rows[0], StringComparison.Ordinal);
        Assert.Contains("cost not known", rows[1], StringComparison.Ordinal);
        Assert.Contains("Cost of an earlier sale", rows[3], StringComparison.Ordinal);
        Assert.Contains("-250.00", rows[3], StringComparison.Ordinal);
        Assert.Contains("3 bag", rows[4], StringComparison.Ordinal);
        Assert.Contains("are not counted: 2", page.Markup, StringComparison.Ordinal);
        Assert.Equal(7, page.FindComponent<ReportHeader>().Instance.Csv!().Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void The_valuation_lists_what_is_left_of_each_purchase()
    {
        _stock.Valuation = new(true, [new(Rice, "Rice", "bag", 11, 1120, 0, false,
            [new(null, null, null, null, 10, 100, 1000), new(new(2026, 12, 1), Guid.CreateVersion7(), "PB-1", "Seller", 1, 120, 120)])]);
        var page = Render<StockValuationReport>();

        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll("tbody tr").Count));
        Assert.Equal(Today, _stock.Asked.To);
        Assert.Contains("Opening stock", page.FindAll("tbody tr")[1].TextContent, StringComparison.Ordinal);
        Assert.Equal("1,120.00", page.FindAll("tbody tr")[3].Children.Last().TextContent);
        Assert.EndsWith("\"1120.00\"\r\n", page.FindComponent<ReportHeader>().Instance.Csv!(), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_any_tracked_product_the_reports_say_how_to_start()
    {
        _invoices.Products.Add(new(Rice, "Rice", "bag", 150, 100, true, true));
        Assert.All(new IRenderedComponent<IComponent>[] { Render<StockSummaryReport>(), Render<StockLedgerReport>(), Render<StockValuationReport>() },
            page => page.WaitForAssertion(() => Assert.Equal("products", page.Find(".no-stock a").GetAttribute("href"))));
    }

    [Fact]
    public async Task A_line_for_a_stock_product_says_so_and_keeps_its_unit()
    {
        var line = new InvoiceLineDraft();
        var product = new ProductDto(Rice, "Rice", "bag", 150, 100, true, true, TrackStock: true);
        var editor = Render<InvoiceLineEditor>(p => p.Add(e => e.Line, line).Add(e => e.Products, [product]));
        bool UnitIsFixed() => editor.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Unit").Instance.ReadOnly;
        Task Describe(string text) => editor.InvokeAsync(() => editor.FindComponent<MudAutocomplete<string>>().Instance.ValueChanged.InvokeAsync(text));

        await Describe("Rice");
        editor.Render();
        Assert.Contains("Stock item", editor.Markup, StringComparison.Ordinal);
        Assert.True(UnitIsFixed());

        await Describe("Rice, broken");
        editor.Render();
        Assert.Null(line.ProductId);
        Assert.DoesNotContain("Stock item", editor.Markup, StringComparison.Ordinal);
        Assert.False(UnitIsFixed());
    }

    private static StockSummaryRowDto Row(string name, decimal opening, decimal openingValue, decimal bought, decimal boughtValue, decimal sold, decimal cost) =>
        new(Guid.CreateVersion7(), name, "bag", opening, openingValue, bought, boughtValue, sold, cost,
            opening + bought - sold, openingValue + boughtValue - cost, 0, false);

    private static Task Set(IRenderedComponent<ProductForm> page, string label, string value) => page.InvokeAsync(() =>
        page.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label!.StartsWith(label, StringComparison.Ordinal)).Instance.ValueChanged.InvokeAsync(value));

    private static Task SetNumber(IRenderedComponent<ProductForm> page, string label, decimal value) => page.InvokeAsync(() =>
        page.FindComponents<MudNumericField<decimal?>>().Single(f => f.Instance.Label == label).Instance.ValueChanged.InvokeAsync(value));

    private sealed class FakeStock : IStockService
    {
        private TaskCompletionSource<List<StockSummaryRowDto>>? _hold;

        public List<StockSummaryRowDto> Summary { get; } = [];
        public StockLedgerDto? Ledger { get; set; }
        public StockValuationDto Valuation { get; set; } = new(false, []);
        public bool OnDocuments { get; set; }
        public bool FailNext { get; set; }
        public (DateOnly? From, DateOnly? To) Asked { get; private set; }
        public Guid? AskedProduct { get; private set; }

        public TaskCompletionSource<List<StockSummaryRowDto>> HoldNext() => _hold = new();

        public async Task<ApiResult<List<StockSummaryRowDto>>> GetSummaryAsync(Guid companyId, DateOnly? from, DateOnly? to)
        {
            Asked = (from, to);
            if (FailNext)
            {
                FailNext = false;
                return new(null, "Server is busy", 500);
            }

            (var held, _hold) = (_hold, null);
            return new(held is null ? [.. Summary] : await held.Task, null, 200);
        }

        public Task<ApiResult<StockLedgerDto>> GetLedgerAsync(Guid companyId, Guid productId, DateOnly? from, DateOnly? to)
        {
            (Asked, AskedProduct) = ((from, to), productId);
            return Task.FromResult(Ledger is null ? new ApiResult<StockLedgerDto>(null, "Not tracked", 404) : new(Ledger, null, 200));
        }

        public Task<ApiResult<StockValuationDto>> GetValuationAsync(Guid companyId, DateOnly? asOf)
        {
            Asked = (null, asOf);
            return Task.FromResult(new ApiResult<StockValuationDto>(Valuation, null, 200));
        }

        public Task<ApiResult<bool>> IsOnDocumentsAsync(Guid companyId, Guid productId) => Task.FromResult(new ApiResult<bool>(OnDocuments, null, 200));
    }

    private sealed class Browser : IPlatformInfo
    {
        public string FormFactor => "Desktop";
        public string Platform => "Web";
    }

    private sealed class NoPrinter : IPrintService
    {
        public Task PrintAsync(string title, bool landscape = false) => Task.CompletedTask;
    }

    private sealed class CompanyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new CompanyDetails(Guid.NewGuid(), "Himalaya Traders", null, null, null, null, "AD", "NPR", "Asia/Kathmandu", 4)),
            });
    }
}
