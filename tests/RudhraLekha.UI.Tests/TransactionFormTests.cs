using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Pages.Transactions;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class TransactionFormTests : ComponentTestContext
{
    private readonly FakeSession _session = new(calendar: "AD");
    private readonly EntryHandler _books = new();
    private readonly FakeAttachments _files = new();
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;
    private readonly IRenderedComponent<MudPopoverProvider> _options;

    public TransactionFormTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(_session, _books);
        Services.AddSingleton<IAttachmentService>(_files);
        Services.AddSingleton<IDocumentCapture>(new FakeCapture());
        _options = Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
    }

    [Fact]
    public void Both_account_pickers_have_named_dropdown_buttons()
    {
        var page = NewEntry();
        var pickers = page.FindAll(".mud-autocomplete");
        Assert.Equal(2, pickers.Count);
        foreach (var picker in pickers)
        {
            var label = picker.QuerySelector("label")!.TextContent.Trim(' ', '*');
            Assert.Contains(picker.QuerySelectorAll("button"), b => b.GetAttribute("aria-label") == label);
        }
    }

    [Fact]
    public async Task An_unknown_party_can_be_added_from_the_entry()
    {
        var page = NewEntry();
        page.FindAll(".mud-autocomplete input").First().Input("Ram Store");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-unknown-party] button")));
        await page.Find("[data-unknown-party] button").ClickAsync(new());

        Assert.Equal(("Ram Store", "Customer"), (Assert.Single(_books.Parties).Name, _books.Parties[0].PartyType));
        page.WaitForAssertion(() => Assert.Equal("Ram Store", page.FindAll(".mud-autocomplete input").First().GetAttribute("value")));
    }

    [Fact]
    public async Task Invalid_draft_stays_open_without_posting_or_uploading_files()
    {
        var page = NewEntry();
        StageReceipt(page);
        await page.Find("[data-enter-save]").ClickAsync(new());

        Assert.Empty(_books.Posts);
        Assert.Empty(_files.Uploads);
        Assert.NotEmpty(page.FindAll(".mud-input-error"));
        Assert.Single(page.FindAll(".attachment-row"));
    }

    [Theory]
    [InlineData(TransactionType.PaymentIn, "Buyer", "Cash")]
    [InlineData(TransactionType.PaymentOut, "Cash", "Buyer")]
    [InlineData(TransactionType.Expense, "Cash", "Rent")]
    [InlineData(TransactionType.OtherIncome, "Interest", "Cash")]
    [InlineData(TransactionType.TransferMoney, "Cash", "Bank")]
    public async Task Editing_an_entry_preserves_both_sides_and_the_original_date(TransactionType type, string from, string to)
    {
        _books.Existing = _books.Entry(_session.CurrentCompany.CompanyId, type, from, to);
        var page = Render<TransactionForm>(p => p.Add(c => c.TransactionId, _books.Existing.Id));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        Amount(page, 125);
        await page.Find("[data-enter-save]").ClickAsync(new());

        var update = Assert.Single(_books.Updates);
        Assert.Equal(_books.Ids[from], update.FromAccountId);
        Assert.Equal(_books.Ids[to], update.ToAccountId);
        Assert.Equal(125, update.Amount);
        Assert.Equal(_books.Existing.Date, update.Date);
        Assert.Equal(type is TransactionType.PaymentIn or TransactionType.PaymentOut, update.CheckForDuplicates);
        Assert.Empty(_books.Posts);
    }

    [Fact]
    public async Task Retrying_after_a_lost_reply_posts_one_identifier_and_uploads_only_after_success()
    {
        var page = NewEntry();
        SelectFirst(page, "Buyer");
        Amount(page, 75);
        StageReceipt(page);
        _books.FailNext = true;
        await page.Find("[data-enter-save]").ClickAsync(new());
        Assert.Single(_books.Posts);
        Assert.Empty(_files.Uploads);
        await page.Find("[data-enter-save]").ClickAsync(new());

        Assert.Equal(2, _books.Posts.Count);
        var first = _books.Posts.First();
        Assert.NotNull(first.Id);
        Assert.Equal(first, _books.Posts.Last());
        Assert.Equal(_books.Ids["Buyer"], first.FromAccountId);
        Assert.Equal(_books.Ids["Cash"], first.ToAccountId);
        Assert.Equal(first.Id, Assert.Single(_files.Uploads).Entry);
        Assert.EndsWith("/transactions", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task Saving_tells_the_list_which_entry_to_point_out()
    {
        var page = NewEntry();
        SelectFirst(page, "Buyer");
        Amount(page, 75);
        await page.Find("[data-enter-save]").ClickAsync(new());

        var state = Services.GetRequiredService<NavigationManager>().HistoryEntryState;
        Assert.NotNull(SavedEntryNotice.Read(state, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("attachments", 1)]
    [InlineData(null, 0)]
    public void The_attachment_shortcut_opens_the_entry_at_its_attachments(string? show, int focused)
    {
        _books.Existing = _books.Entry(_session.CurrentCompany.CompanyId, TransactionType.PaymentIn, "Buyer", "Cash");
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"transactions/{_books.Existing.Id}/edit" + (show is null ? "" : $"?show={show}"));
        var page = Render<TransactionForm>(p => p.Add(c => c.TransactionId, _books.Existing.Id));

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        Assert.Equal(focused, JSInterop.Invocations.Count(i => i.Identifier == "Blazor._internal.domWrapper.focus"));
    }

    [Fact]
    public async Task Save_and_new_resets_the_draft_and_keeps_the_payment_method()
    {
        var page = NewEntry();
        SelectFirst(page, "Buyer");
        Amount(page, 75);
        StageReceipt(page);
        var saveAndNew = page.FindComponents<MudButton>().Single(b =>
            b.Instance.Color == Color.Primary && b.Instance.Variant == Variant.Outlined);
        await saveAndNew.Find("button").ClickAsync(new());

        var saved = Assert.Single(_books.Posts);
        Assert.Equal(saved.Id, Assert.Single(_files.Uploads).Entry);
        Assert.Empty(page.FindAll(".attachment-row"));
        Assert.True(string.IsNullOrEmpty(page.FindComponent<MudNumericField<decimal?>>().Find("input").GetAttribute("value")));
        Assert.True(string.IsNullOrEmpty(page.Find(".mud-autocomplete input").GetAttribute("value")));
        SelectFirst(page, "Buyer");
        Amount(page, 22);
        await page.Find("[data-enter-save]").ClickAsync(new());

        Assert.Equal(2, _books.Posts.Count);
        var next = _books.Posts.Last();
        Assert.NotEqual(saved.Id, next.Id);
        Assert.Equal(saved.ToAccountId, next.ToAccountId);
        Assert.Equal(22, next.Amount);
        Assert.Single(_files.Uploads);
    }

    [Theory]
    [InlineData("continue")]
    [InlineData("back")]
    [InlineData("company")]
    [InlineData("user")]
    public async Task Duplicate_confirmation_applies_only_to_the_original_draft_and_session(string decision)
    {
        _books.Warn = true;
        var page = NewEntry();
        SelectFirst(page, "Buyer");
        Amount(page, 50);
        StageReceipt(page);

        var pending = page.Find("[data-enter-save]").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(3, _dialogs.FindAll(".mud-dialog-actions button").Count));
        Assert.Empty(_files.Uploads);
        if (decision == "company") await page.InvokeAsync(() => _session.SelectCompanyAsync(Guid.CreateVersion7()));
        if (decision == "user") await page.InvokeAsync(_session.SwitchUser);
        var buttons = _dialogs.FindAll(".mud-dialog-actions button");
        (decision == "back" ? buttons.First() : buttons.Last()).Click();
        await pending;

        var original = _books.Posts.First();
        Assert.True(original.CheckForDuplicates);
        if (decision == "continue")
        {
            Assert.Equal(2, _books.Posts.Count);
            Assert.Equal(original with { CheckForDuplicates = false, Date = new DateOnly(2026, 11, 26) }, _books.Posts.Last());
            Assert.Equal(original.Id, Assert.Single(_files.Uploads).Entry);
        }
        else
        {
            Assert.Single(_books.Posts);
            Assert.Empty(_files.Uploads);
        }
    }

    [Fact]
    public async Task An_old_entry_on_a_built_in_account_asks_for_another_category()
    {
        _books.Existing = _books.Entry(_session.CurrentCompany.CompanyId, TransactionType.Expense, "Cash", "Purchases");
        var page = Render<TransactionForm>(p => p.Add(c => c.TransactionId, _books.Existing.Id));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));

        await page.Find("[data-enter-save]").ClickAsync(new());
        Assert.Empty(_books.Updates);

        SelectFirst(page, "Rent");
        await page.Find("[data-enter-save]").ClickAsync(new());
        Assert.Equal(_books.Ids["Rent"], Assert.Single(_books.Updates).ToAccountId);
    }

    private IRenderedComponent<TransactionForm> NewEntry()
    {
        var page = Render<TransactionForm>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        return page;
    }

    private static void StageReceipt(IRenderedComponent<TransactionForm> page)
    {
        page.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary([1, 2], "bill.pdf", contentType: "application/pdf"));
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".attachment-row")));
    }

    private void SelectFirst(IRenderedComponent<TransactionForm> page, string name)
    {
        page.FindAll(".mud-autocomplete input").First().Input(name);
        _options.WaitForAssertion(() => Assert.Contains(name, _options.Markup));
        _options.FindAll(".mud-list-item").First(item => item.TextContent.Contains(name, StringComparison.Ordinal)).Click();
    }

    private static void Amount(IRenderedComponent<TransactionForm> page, int value) =>
        page.FindComponent<MudNumericField<decimal?>>().Find("input").Change(value.ToString());

    private sealed class EntryHandler : HttpMessageHandler
    {
        public Dictionary<string, Guid> Ids { get; } = new[] { "Buyer", "Cash", "Bank", "Rent", "Interest", "Purchases" }
            .ToDictionary(name => name, _ => Guid.CreateVersion7());
        public TransactionDto? Existing { get; set; }
        public bool FailNext { get; set; }
        public bool Warn { get; set; }
        public List<CreateTransactionRequest> Posts { get; } = [];
        public List<SavePartyRequest> Parties { get; } = [];
        public List<UpdateTransactionRequest> Updates { get; } = [];

        public TransactionDto Entry(Guid company, TransactionType type, string from, string to) =>
            new(Guid.CreateVersion7(), company, type.ToString(), "1", new DateOnly(2026, 11, 26), 50m,
                Ids[from], Ids[to], null, null, null, "Posted", Guid.CreateVersion7(), DateTime.UtcNow);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/');
            var company = Guid.Parse(parts[3]);
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal(Existing!.Id, Guid.Parse(parts[5]));
                Updates.Add((await request.Content!.ReadFromJsonAsync<UpdateTransactionRequest>(ct))!);
                return Json(Existing with { Amount = Updates.Last().Amount });
            }

            if (request.Method == HttpMethod.Post && parts[4] == "parties")
            {
                var party = (await request.Content!.ReadFromJsonAsync<SavePartyRequest>(ct))!;
                Parties.Add(party);
                return Json(new PartyDto(party.Id!.Value, party.Name, party.PartyType, null, null, null, null, null, null, 0, "ToReceive", null, 0, DateTime.UtcNow));
            }

            if (request.Method == HttpMethod.Post)
            {
                var create = (await request.Content!.ReadFromJsonAsync<CreateTransactionRequest>(ct))!;
                Posts.Add(create);
                if (FailNext)
                {
                    FailNext = false;
                    throw new HttpRequestException("Reply lost");
                }

                if (Warn && create.CheckForDuplicates)
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = JsonContent.Create(new
                        {
                            type = DuplicateTransactionWarning.ProblemType,
                            duplicateWarning = new DuplicateTransactionWarning([Entry(company, TransactionType.PaymentIn, "Buyer", "Cash")]),
                        }),
                    };
                }

                return Json(new TransactionDto(create.Id!.Value, company, create.Type, "1", create.Date ?? new DateOnly(2026, 12, 1),
                    create.Amount, create.FromAccountId, create.ToAccountId, create.Remarks, null, null, "Posted",
                    Guid.CreateVersion7(), DateTime.UtcNow));
            }

            return parts[4] switch
            {
                "parties" => Json<PartyDto[]>([new(Ids["Buyer"], "Buyer", "Customer", null, null, null, null, null, null,
                    0, "ToReceive", null, 0, DateTime.UtcNow)]),
                "accounts" => Json<MoneyAccountDto[]>([new(Ids["Cash"], "Cash", "Cash", null, null, 0, null, true, 0),
                    new(Ids["Bank"], "Bank", "Bank", null, null, 0, null, false, 0)]),
                "categories" => Json<CategoryDto[]>([new(Ids["Rent"], "Rent", "Expense"), new(Ids["Interest"], "Interest", "Income"),
                    new(Ids["Purchases"], "Purchases", "Expense", BuiltIn: true)]),
                "transactions" => Json(Existing!),
                _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath),
            };
        }

        private static HttpResponseMessage Json<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
