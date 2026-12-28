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
using RudhraLekha.UI.Pages;
using RudhraLekha.UI.Pages.Invoices;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

/// <summary>One page can serve two addresses. The router then keeps the component and passes it nothing new.</summary>
public sealed class SharedAddressTests : ComponentTestContext
{
    private readonly FakeInvoices _invoices = new();
    private readonly Books _books = new();

    public SharedAddressTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(new FakeSession(calendar: "AD"), _books);
        Services.AddSingleton<IInvoiceService>(_invoices);
        Services.AddSingleton<IAttachmentService>(new FakeAttachments());
        Services.AddSingleton<IDocumentCapture>(new FakeCapture());
    }

    private NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();

    /// <summary>Through the app's own router, since the page depends on what it passes on.</summary>
    [Theory]
    [InlineData("sales", "Sales", "purchases", "Purchases")]
    [InlineData("expenses", "Expense", "income", "Other Income")]
    [InlineData("reports/sales-register", "Sales register", "reports/purchase-register", "Purchase register")]
    public void The_router_tells_a_page_that_its_address_changed(string from, string fromTitle, string to, string toTitle)
    {
        var preferences = new FakePreferences { Platform = "Windows" };
        var sync = new ManualSync(SyncState.Synced);
        Services.AddSingleton<IPlatformInfo>(preferences);
        Services.AddSingleton<IThemeService>(preferences);
        Services.AddSingleton<ILanguageService>(preferences);
        Services.AddSingleton<ISyncService>(sync);
        Services.AddSingleton<IConnectivityService>(sync);
        Navigation.NavigateTo(from);
        var app = Render<Routes>();
        app.WaitForAssertion(() => Assert.Equal(fromTitle, app.Find("h1").TextContent.Trim()));

        app.InvokeAsync(() => Navigation.NavigateTo(to));

        app.WaitForAssertion(() => Assert.Equal(toTitle, app.Find("h1").TextContent.Trim()));
    }

    [Fact]
    public void Going_from_sales_to_purchases_shows_purchases_without_the_old_search()
    {
        Render<MudPopoverProvider>();
        _invoices.Saved.Add(FakeInvoices.Document(Request("SalesInvoice"), "INV-1"));
        _invoices.Saved.Add(FakeInvoices.Document(Request("PurchaseBill"), "PB-1"));
        var app = Open("sales");
        app.WaitForAssertion(() => Assert.Contains("INV-1", app.Markup, StringComparison.Ordinal));
        app.Find(".list-search input").Input("nothing like it");
        app.WaitForAssertion(() => Assert.DoesNotContain("INV-1", app.Markup, StringComparison.Ordinal));
        var list = app.FindComponent<InvoiceList>().Instance;

        GoTo(app, "sales", "purchases");

        app.WaitForAssertion(() => Assert.Contains("PB-1", app.Markup, StringComparison.Ordinal));
        Assert.Equal("Purchases", app.Find("h1").TextContent);
        Assert.Contains("kind=PurchaseBill", app.Find(".page-header a").GetAttribute("href"), StringComparison.Ordinal);
        Assert.Same(list, app.FindComponent<InvoiceList>().Instance);
    }

    [Fact]
    public void Going_from_expense_to_other_income_shows_other_income()
    {
        Render<MudPopoverProvider>();
        var app = Open("expenses");
        app.WaitForAssertion(() => Assert.Equal("Expense", app.Find("h1").TextContent));

        GoTo(app, "expenses", "income");

        app.WaitForAssertion(() => Assert.Equal("Other Income", app.Find("h1").TextContent));
    }

    [Fact]
    public void Leaving_does_not_load_the_page_again()
    {
        Render<MudPopoverProvider>();
        var app = Open("expenses");
        app.WaitForAssertion(() => Assert.NotEmpty(app.FindAll(".add-category:not([disabled])")));
        var before = _books.Requests;

        GoTo(app, "expenses", "settings");

        Assert.Equal(before, _books.Requests);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(-1, false)]
    public void A_converted_proforma_keeps_a_due_date_that_has_not_passed(int days, bool kept)
    {
        Render<MudPopoverProvider>();
        var due = CompanyClock.Today("Asia/Kathmandu", TimeProvider.System).AddDays(days);
        var proforma = FakeInvoices.Document(Request("SalesProforma") with { DueDate = due }, "PI-1");
        _invoices.Saved.Add(proforma);
        Navigation.NavigateTo($"invoices/new?kind=SalesInvoice&from={proforma.Summary.Id}");
        var page = Render<InvoiceForm>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));

        page.Find("[data-enter-save]").Click();

        page.WaitForAssertion(() => Assert.Equal(kept ? due : null, Assert.Single(_invoices.Added).DueDate));
    }

    private IRenderedComponent<CascadingValue<string>> Open(string path)
    {
        Navigation.NavigateTo(path);
        return Render<CascadingValue<string>>(p => Routed(p, path, path));
    }

    /// <summary>As the router does it: the address changes and the same page is rendered again.</summary>
    private void GoTo(IRenderedComponent<CascadingValue<string>> app, string from, string path)
    {
        Navigation.NavigateTo(path);
        app.Render(p => Routed(p, path, from));
    }

    private static void Routed(ComponentParameterCollectionBuilder<CascadingValue<string>> parameters, string path, string page) => parameters
        .Add(v => v.Name, BookPage.AddressParameter)
        .Add(v => v.Value, path)
        .AddChildContent(b =>
        {
            b.OpenComponent(0, page is "sales" or "purchases" ? typeof(InvoiceList) : typeof(CategoryEntries));
            b.CloseComponent();
        });

    private SaveInvoiceRequest Request(string kind) => InvoiceChanges.WithTotals(new SaveInvoiceRequest(
        Guid.CreateVersion7(), kind, new DateOnly(2026, 12, 1), _books.Party, [new("Rice", 1, 100, "kg")], null!));

    private sealed class Books : HttpMessageHandler
    {
        public Guid Party { get; } = Guid.CreateVersion7();
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var parts = request.RequestUri!.AbsolutePath.Split('/');
            return Task.FromResult(parts.Length == 4
                ? Json(new CompanyDetails(Guid.Parse(parts[3]), "Himalaya Traders", null, null, null, null, "AD", "NPR", "Asia/Kathmandu", 4))
                : parts[4] == "parties"
                    ? Json<PartyDto[]>([new(Party, "Buyer", "Customer", null, null, null, null, null, null, 0, "ToReceive", null, 0, DateTime.UtcNow)])
                    : Json(Array.Empty<object>()));
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
