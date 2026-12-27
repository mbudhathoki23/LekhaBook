using System.Net;
using System.Net.Http.Json;
using Bunit;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Pages;
using RudhraLekha.UI.Pages.Transactions;

namespace RudhraLekha.UI.Tests;

/// <summary>The dashboard's two pages, amounts set as figures, and entries under their day (D61).</summary>
public sealed class OpenLedgerTests : ComponentTestContext
{
    private readonly FakeSession _session = new(calendar: "AD");
    private readonly BooksHandler _books;

    public OpenLedgerTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _books = new BooksHandler(_session.CurrentCompany.CompanyId);
        Services.AddTestBooks(_session, _books);
        Render<MudPopoverProvider>();
    }

    [Theory]
    [InlineData(1234567.5, "Rs. ", "12,34,567", ".50")]
    [InlineData(-19515, "-Rs. ", "19,515", ".00")]
    [InlineData(0, "Rs. ", "0", ".00")]
    public void An_amount_splits_into_unit_rupees_and_paisa(double amount, string unit, string rupees, string paisa) =>
        Assert.Equal((unit, rupees, paisa), Money.Parts((decimal)amount));

    [Fact]
    public void A_figure_reads_exactly_like_the_plain_amount()
    {
        var figure = Render<MoneyFigure>(p => p.Add(f => f.Amount, -1234567.5m));

        Assert.Equal(Money.Format(-1234567.5m), figure.Find(".money-figure").TextContent);
    }

    [Fact]
    public void Each_page_of_the_dashboard_lists_its_three_largest_balances()
    {
        var page = Render<Home>();

        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".ledger-lines").Count));
        Assert.Equal(["Rs. 1,000.00", "Rs. 45.00"], page.FindAll(".ledger-total .money-figure").Select(f => f.TextContent));
        Assert.Equal(["Debtor 4", "Debtor 3", "Debtor 2"],
            page.FindAll(".ledger-page.incoming .ledger-line-name").Select(n => n.TextContent));
        Assert.Equal(["45.00"], page.FindAll(".ledger-page.outgoing .ledger-line-amount").Select(n => n.TextContent));
    }

    [Fact]
    public void Cash_below_zero_is_marked_and_a_positive_bank_balance_is_not()
    {
        var page = Render<Home>();

        page.WaitForAssertion(() => Assert.Equal("-Rs. 10.00", page.Find(".ledger-holding.overdrawn .money-figure").TextContent));
        Assert.Single(page.FindAll(".ledger-holding.overdrawn"));
    }

    [Fact]
    public void Entries_in_date_order_sit_under_one_heading_per_day()
    {
        var page = Render<TransactionsList>();

        page.WaitForAssertion(() => Assert.Equal(
            ["2026-12-02", "2026-12-01"], page.FindAll(".transaction-day time").Select(t => t.GetAttribute("datetime"))));
        Assert.Equal([1, 2], page.FindAll(".transaction-rows").Select(day => day.QuerySelectorAll(".transaction-row").Length));
        Assert.Empty(page.FindAll(".transaction-meta time"));
    }

    [Fact]
    public async Task Entries_sorted_by_amount_show_their_own_date_instead()
    {
        var page = Render<TransactionsList>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".transaction-row")));

        var sort = page.FindComponents<MudSelect<string>>().Last();
        await page.InvokeAsync(() => sort.Instance.ValueChanged.InvokeAsync("amount"));

        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".transaction-day")));
        Assert.Equal(3, page.FindAll(".transaction-meta time").Count);
    }

    private sealed class BooksHandler(Guid company) : HttpMessageHandler
    {
        private readonly Guid _party = Guid.CreateVersion7();
        private readonly Guid _cash = Guid.CreateVersion7();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.Split('/')[^1] switch
            {
                "transactions" => Json(new[] { Entry(1, 100), Entry(1, 300), Entry(2, 200) }),
                "parties" => Json(new[] { 100m, 200m, 300m, 400m, -45m }.Select((balance, i) => Party(balance, i + 1)).ToArray()),
                "accounts" => Json(new[] { Account("Cash", -10), Account("Bank", 500) }),
                "categories" => Json(Array.Empty<CategoryDto>()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });

        private TransactionDto Entry(int day, decimal amount) =>
            new(Guid.CreateVersion7(), company, "PaymentIn", "1", new DateOnly(2026, 12, day), amount, _party, _cash, null, null, null,
                "Posted", Guid.CreateVersion7(), DateTime.UtcNow);

        private static PartyDto Party(decimal balance, int number) =>
            new(Guid.CreateVersion7(), balance > 0 ? $"Debtor {number}" : "Creditor", "Customer", null, null, null, null, null, null, 0,
                "ToReceive", null, balance, DateTime.UtcNow);

        private MoneyAccountDto Account(string type, decimal balance) =>
            new(type == "Cash" ? _cash : Guid.CreateVersion7(), type, type, null, null, 0, null, false, balance);

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
