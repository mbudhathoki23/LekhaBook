using System.Net;
using System.Net.Http.Json;
using Bunit;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Pages.Parties;
using RudhraLekha.UI.Pages.Transactions;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class DesignReviewTests : ComponentTestContext
{
    private readonly FakeSession _session = new(calendar: "AD");
    private readonly BooksHandler _books;

    public DesignReviewTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _books = new BooksHandler(_session.CurrentCompany.CompanyId);
        Services.AddTestBooks(_session, _books);
        Render<MudPopoverProvider>();
    }

    [Fact]
    public void Entries_are_titled_with_who_they_are_with()
    {
        var page = Render<TransactionsList>();

        page.WaitForAssertion(() => Assert.Equal(
            ["Cash – Bank", "Tea", "Mountain Supply", "Himal Retail"],
            page.FindAll(".transaction-row strong").Select(e => e.TextContent)));
        Assert.Equal(4, page.FindAll(".transaction-type").Count);
    }

    [Fact]
    public void Entries_can_be_searched_by_party_name()
    {
        var page = Render<TransactionsList>();
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll(".transaction-row").Count));

        page.Find(".transaction-filters input").Input("himal");

        page.WaitForAssertion(() => Assert.Equal("Himal Retail", Assert.Single(page.FindAll(".transaction-row strong")).TextContent));
    }

    [Fact]
    public void An_entry_without_a_readable_name_is_titled_with_its_type()
    {
        _books.HideNames = true;
        var page = Render<TransactionsList>();

        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll(".transaction-row").Count));
        Assert.Empty(page.FindAll(".transaction-type"));
        Assert.All(page.FindAll(".transaction-row strong"), title => Assert.NotEmpty(title.TextContent));
    }

    [Fact]
    public void Party_balance_tiles_are_buttons_that_toggle_the_filter()
    {
        var page = Render<PartyList>();
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".row-item").Count));

        page.Find("button.summary-tile").Click();
        Assert.Equal("true", page.Find("button.summary-tile").GetAttribute("aria-pressed"));
        Assert.Contains("Himal Retail", Assert.Single(page.FindAll(".row-item")).TextContent);

        page.Find("button.summary-tile").Click();
        Assert.Equal("false", page.Find("button.summary-tile").GetAttribute("aria-pressed"));
        Assert.Equal(2, page.FindAll(".row-item").Count);
    }

    private sealed class BooksHandler(Guid company) : HttpMessageHandler
    {
        private readonly Guid _customer = Guid.CreateVersion7();
        private readonly Guid _supplier = Guid.CreateVersion7();
        private readonly Guid _cash = Guid.CreateVersion7();
        private readonly Guid _bank = Guid.CreateVersion7();
        private readonly Guid _tea = Guid.CreateVersion7();

        public bool HideNames { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Respond(request.RequestUri!.AbsolutePath.Split('/')[^1]));

        private HttpResponseMessage Respond(string resource)
        {
            if (HideNames && resource != "transactions") return new HttpResponseMessage(HttpStatusCode.Forbidden);

            return resource switch
            {
                "transactions" => Json(new[]
                {
                    Entry("PaymentIn", 1, _customer, _cash), Entry("PaymentOut", 2, _cash, _supplier),
                    Entry("Expense", 3, _cash, _tea), Entry("TransferMoney", 4, _cash, _bank),
                }),
                "parties" => Json(new[] { Party(_customer, "Himal Retail", "Customer", 120), Party(_supplier, "Mountain Supply", "Supplier", -45) }),
                "accounts" => Json(new[]
                {
                    new MoneyAccountDto(_cash, "Cash", "Cash", null, null, 0, null, false, 0),
                    new MoneyAccountDto(_bank, "Bank", "Bank", null, null, 0, null, false, 0),
                }),
                "categories" => Json(new[] { new CategoryDto(_tea, "Tea", "Expense") }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }

        private TransactionDto Entry(string type, int day, Guid from, Guid to) =>
            new(Guid.CreateVersion7(), company, type, "1", new DateOnly(2026, 12, day), 100, from, to, null, null, null,
                "Posted", Guid.CreateVersion7(), DateTime.UtcNow);

        private static PartyDto Party(Guid id, string name, string type, decimal balance) =>
            new(id, name, type, null, null, null, null, null, null, 0, "ToReceive", null, balance, DateTime.UtcNow);

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
