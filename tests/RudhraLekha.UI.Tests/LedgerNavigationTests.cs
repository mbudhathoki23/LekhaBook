using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Pages.Accounts;
using RudhraLekha.UI.Pages.Parties;
using RudhraLekha.UI.Pages.Transactions;

namespace RudhraLekha.UI.Tests;

public sealed class LedgerNavigationTests : TestContext
{
    private readonly FakeSession _session = new(calendar: "AD");
    private readonly BookHandler _books = new();
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;

    public LedgerNavigationTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(_session, _books);
        RenderComponent<MudPopoverProvider>();
        _dialogs = RenderComponent<MudDialogProvider>();
    }

    [Theory]
    [InlineData("parties", "same")]
    [InlineData("accounts", "same")]
    [InlineData("transactions", "same")]
    [InlineData("parties", "record")]
    [InlineData("accounts", "record")]
    [InlineData("transactions", "record")]
    [InlineData("parties", "user")]
    [InlineData("accounts", "company")]
    [InlineData("transactions", "company")]
    public async Task Delete_or_void_requires_confirmation_for_the_active_record(string resource, string change)
    {
        var company = _session.CurrentCompany.CompanyId;
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();

        switch (resource)
        {
            case "parties":
                var party = RenderComponent<PartyDetail>(p => p.Add(c => c.PartyId, first));
                await ConfirmAsync(party, () => party.SetParametersAndRender(p => p.Add(c => c.PartyId, second)));
                break;
            case "accounts":
                var account = RenderComponent<AccountDetail>(p => p.Add(c => c.AccountId, first));
                await ConfirmAsync(account, () => account.SetParametersAndRender(p => p.Add(c => c.AccountId, second)));
                break;
            default:
                var transaction = RenderComponent<TransactionForm>(p => p.Add(c => c.TransactionId, first));
                await ConfirmAsync(transaction, () => transaction.SetParametersAndRender(p => p.Add(c => c.TransactionId, second)));
                break;
        }

        if (change == "same") Assert.Equal($"/api/companies/{company}/{resource}/{first}", Assert.Single(_books.Deletes));
        else Assert.Empty(_books.Deletes);

        async Task ConfirmAsync(IRenderedFragment page, Action selectNext)
        {
            page.WaitForAssertion(() => Assert.Single(page.FindComponents<MudButton>(), b => b.Instance.Color == Color.Error));
            var pending = page.FindComponents<MudButton>().Single(b => b.Instance.Color == Color.Error).Find("button").ClickAsync(new());
            _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-dialog-actions button").Count));
            if (change == "record") selectNext();
            if (change == "user") await page.InvokeAsync(_session.SwitchUser);
            if (change == "company") await page.InvokeAsync(() => _session.SelectCompanyAsync(Guid.CreateVersion7()));
            _dialogs.FindAll(".mud-dialog-actions button").Last().Click();
            await pending;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retrying_a_lost_reply_reuses_the_draft_id(bool party)
    {
        IRenderedFragment page = party ? RenderComponent<PartyForm>() : RenderComponent<AccountForm>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        page.FindComponents<MudTextField<string>>().First().Find("input").Change("Himalaya");
        _books.FailNextPost = true;

        await page.Find("[data-enter-save]").ClickAsync(new());
        Assert.Single(_books.Creates);
        await page.Find("[data-enter-save]").ClickAsync(new());

        Assert.Equal(2, _books.Creates.Count);
        Assert.NotEqual(Guid.Empty, _books.Creates[0]);
        Assert.Equal(_books.Creates[0], _books.Creates[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_new_form_starts_empty_when_reusing_the_editor(bool party)
    {
        var first = Guid.CreateVersion7();
        if (party)
        {
            var page = RenderComponent<PartyForm>(p => p.Add(c => c.PartyId, first));
            page.WaitForAssertion(() => Assert.Equal(first.ToString(), Name(page)));
            page.SetParametersAndRender(p => p.Add(c => c.PartyId, (Guid?)null));
            Assert.True(string.IsNullOrEmpty(Name(page)));
        }
        else
        {
            var page = RenderComponent<AccountForm>(p => p.Add(c => c.AccountId, first));
            page.WaitForAssertion(() => Assert.Equal(first.ToString(), Name(page)));
            page.SetParametersAndRender(p => p.Add(c => c.AccountId, (Guid?)null));
            Assert.True(string.IsNullOrEmpty(Name(page)));
        }

        static string? Name(IRenderedFragment page) => page.FindComponents<MudTextField<string>>().First().Find("input").GetAttribute("value");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_balance_adjustment_cannot_outlive_its_ledger(bool leave)
    {
        var company = _session.CurrentCompany.CompanyId;
        var id = Guid.CreateVersion7();
        var page = RenderComponent<AccountDetail>(p => p.Add(c => c.AccountId, id));
        var pending = page.Find("button.adjust-balance").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-dialog-actions button").Count));
        _dialogs.FindComponent<MudNumericField<decimal?>>().Find("input").Input("42");
        if (leave) page.SetParametersAndRender(p => p.Add(c => c.AccountId, Guid.CreateVersion7()));
        _dialogs.FindAll(".mud-dialog-actions button").Last().Click();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        if (leave) Assert.Empty(_books.Adjustments);
        else Assert.Equal($"/api/companies/{company}/accounts/{id}/adjustments", Assert.Single(_books.Adjustments));
    }

    [Fact]
    public async Task A_slow_ledger_response_cannot_replace_a_newer_selection()
    {
        var page = RenderComponent<PartyDetail>(p => p.Add(c => c.PartyId, Guid.CreateVersion7()));
        var slow = Guid.CreateVersion7();
        var current = Guid.CreateVersion7();
        _books.Hold = slow;
        var waiting = page.InvokeAsync(() => page.Instance.SetParametersAsync(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(PartyDetail.PartyId)] = slow })));
        await _books.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        page.SetParametersAndRender(p => p.Add(c => c.PartyId, current));
        page.WaitForAssertion(() => Assert.Contains(current.ToString(), page.Markup));

        _books.Release.SetResult();
        await waiting;

        Assert.DoesNotContain(slow.ToString(), page.Markup);
        Assert.Contains(current.ToString(), page.Markup);
    }

    private sealed class BookHandler : HttpMessageHandler
    {
        public List<string> Deletes { get; } = [];
        public List<string> Adjustments { get; } = [];
        public List<Guid> Creates { get; } = [];
        public bool FailNextPost { get; set; }
        public Guid? Hold { get; set; }
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete)
            {
                Deletes.Add(path);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var parts = path.Split('/');
            var company = Guid.Parse(parts[3]);
            if (parts.Length == 4)
            {
                return Json(new CompanyDetails(company, "Himalaya Traders", null, null, null, null, "AD", "NPR", "UTC", 1));
            }

            if (parts[4] == "logo") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Post)
            {
                if (parts[^1] == "adjustments")
                {
                    Adjustments.Add(path);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                var created = parts[4] == "parties"
                    ? (await request.Content!.ReadFromJsonAsync<SavePartyRequest>(cancellationToken))!.Id
                    : (await request.Content!.ReadFromJsonAsync<SaveMoneyAccountRequest>(cancellationToken))!.Id;
                Creates.Add(created.GetValueOrDefault());
                if (FailNextPost)
                {
                    FailNextPost = false;
                    throw new HttpRequestException("Response lost");
                }

                return Json(Record(parts[4], created.GetValueOrDefault(), company));
            }

            if (parts.Length == 5) return Json(Array.Empty<object>());

            var id = Guid.Parse(parts[5]);
            if (parts[^1] == "ledger") return Json(new LedgerDto(id, 0, null, [], 0));
            if (id == Hold)
            {
                Requested.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return Json(Record(parts[4], id, company));
        }

        private static object Record(string resource, Guid id, Guid company) =>
            resource switch
            {
                "parties" => new PartyDto(id, id.ToString(), "Customer", null, null, null, null, null, null,
                    0, "ToReceive", null, 0, DateTime.UtcNow),
                "accounts" => new MoneyAccountDto(id, id.ToString(), "Bank", null, null, 0, null, false, 0),
                "transactions" => new TransactionDto(id, company, "AddMoney", "1", new DateOnly(2026, 11, 26), 50,
                    Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, null, "Posted", Guid.CreateVersion7(), DateTime.UtcNow),
                _ => throw new InvalidOperationException(resource),
            };

        private static HttpResponseMessage Json<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
