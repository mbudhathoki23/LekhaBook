using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Pages.Transactions;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

/// <summary>The actions behind each entry row, and the highlight on the entry just saved.</summary>
public sealed class EntryRowActionsTests : ComponentTestContext
{
    private readonly FakeSession _session = new(calendar: "AD");
    private readonly EntriesHandler _books;
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;

    public EntryRowActionsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _books = new EntriesHandler(_session.CurrentCompany.CompanyId);
        Services.AddTestBooks(_session, _books);
        Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
    }

    [Fact]
    public void Rows_offer_only_what_the_entry_allows_and_start_out_of_reach()
    {
        var page = ShowList("PaymentIn", "AddMoney", "Void");

        var actions = page.FindAll("[data-swipe-row]").Select(r => r.QuerySelector("[data-swipe-actions]")).ToList();
        Assert.Equal([3, 1], actions.OfType<AngleSharp.Dom.IElement>().Select(a => a.Children.Length).Order().Reverse());
        Assert.Single(actions, a => a is null); // the void entry
        Assert.All(actions.OfType<AngleSharp.Dom.IElement>(), a => Assert.True(a.HasAttribute("inert")));
    }

    [Theory]
    [InlineData(Permission.PaymentInDelete, 2, 0)]
    [InlineData(Permission.PaymentInEdit, 0, 1)]
    public void Actions_follow_the_users_permissions(string denied, int links, int voids)
    {
        _session.Denied.Add(denied);
        var page = ShowList("PaymentIn");

        Assert.Equal(links, page.FindAll("a.swipe-action").Count);
        Assert.Equal(voids, page.FindAll(".swipe-action.danger").Count);
    }

    [Fact]
    public async Task Switching_company_while_the_question_is_open_voids_nothing()
    {
        var page = ShowList("PaymentIn");

        var voiding = page.Find(".swipe-action.danger").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-message-box button").Count));
        await _session.SelectCompanyAsync(Guid.CreateVersion7());
        await _dialogs.FindAll(".mud-message-box button").Single(b => b.TextContent.Contains("Void")).ClickAsync(new());
        await voiding;

        Assert.Equal(0, _books.Deletes);
    }

    [Fact]
    public void Entries_of_a_document_have_no_actions_of_their_own()
    {
        _books.Add("PaymentIn");
        _books.Entries[0] = _books.Entries[0] with { InvoiceId = Guid.CreateVersion7() };

        Assert.Empty(ShowList().FindAll("[data-swipe-actions]"));
    }

    [Fact]
    public void The_list_works_without_the_swipe_script()
    {
        JSInterop.SetupModule("./_content/RudhraLekha.UI/js/swipeRows.js")
            .SetupVoid("attach", _ => true).SetException(new JSException("Failed to fetch"));

        Assert.NotEmpty(ShowList("PaymentIn").FindAll("a.transaction-row"));
    }

    [Fact]
    public void The_attachment_action_opens_the_entry_at_its_attachments()
    {
        var page = ShowList("PaymentIn");

        Assert.Equal(
            [$"transactions/{_books.Entries[0].Id}/edit", $"transactions/{_books.Entries[0].Id}/edit?show=attachments"],
            page.FindAll("a.swipe-action").Select(a => a.GetAttribute("href")));
    }

    [Fact]
    public async Task Voiding_asks_first_and_cancel_changes_nothing()
    {
        var page = ShowList("PaymentIn");

        var voiding = page.Find(".swipe-action.danger").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-message-box button").Count));
        Assert.Equal(0, _books.Deletes);
        Assert.Contains("100", _dialogs.Find(".mud-message-box strong").TextContent); // says which entry
        await _dialogs.FindAll(".mud-message-box button").Single(b => b.TextContent.Contains("Cancel")).ClickAsync(new());
        await voiding;

        Assert.Equal(0, _books.Deletes);
        Assert.NotEmpty(page.FindAll(".swipe-action.danger"));
    }

    [Fact]
    public async Task A_confirmed_void_leaves_the_list_and_its_total()
    {
        var page = ShowList("PaymentIn", "PaymentIn");
        Assert.Contains("200", page.Find(".transaction-summary dd").TextContent);

        await ConfirmVoidAsync(page);

        Assert.Equal(1, _books.Deletes);
        Assert.Single(page.FindAll(".transaction-row"));
        Assert.Contains("100", page.Find(".transaction-summary dd").TextContent);
    }

    [Fact]
    public async Task A_refused_void_leaves_the_row_as_it_was()
    {
        _books.RefuseDelete = true;
        var page = ShowList("PaymentIn");

        await ConfirmVoidAsync(page);

        Assert.Equal(1, _books.Deletes);
        Assert.NotEmpty(page.FindAll(".swipe-action.danger"));
        Assert.Empty(page.FindAll(".transaction-amount small"));
    }

    [Fact]
    public void Only_the_entry_just_saved_is_highlighted()
    {
        _books.Add("PaymentIn", "Expense");
        var saved = _books.Entries[1];
        Services.GetRequiredService<NavigationManager>().NavigateTo("transactions", new NavigationOptions
        {
            HistoryEntryState = SavedEntryNotice.For(saved.Id, DateTimeOffset.UtcNow),
        });

        var page = ShowList();

        Assert.Contains(saved.Id.ToString(), Assert.Single(page.FindAll(".just-saved")).InnerHtml);

        page.Find(".transaction-filters input").Input("expense"); // a redrawn row must not flash again
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".transaction-row")));
        Assert.Empty(page.FindAll(".just-saved"));
    }

    [Fact]
    public void The_saved_notice_expires_and_ignores_other_state()
    {
        var (id, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        var state = SavedEntryNotice.For(id, now);

        Assert.Equal(id, SavedEntryNotice.Read(state, now.AddSeconds(5)));
        Assert.Null(SavedEntryNotice.Read(state, now.AddSeconds(11)));
        Assert.All(new[] { null, "", "saved:x:1", "saved:" + id.ToString("N"), "other" }, s => Assert.Null(SavedEntryNotice.Read(s, now)));
    }

    private IRenderedComponent<TransactionsList> ShowList(params string[] types)
    {
        _books.Add(types);
        var page = Render<TransactionsList>();
        page.WaitForAssertion(() => Assert.Equal(_books.Entries.Count, page.FindAll(".transaction-row").Count));
        return page;
    }

    private async Task ConfirmVoidAsync(IRenderedComponent<TransactionsList> page)
    {
        var voiding = page.Find(".swipe-action.danger").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-message-box button").Count));
        await _dialogs.FindAll(".mud-message-box button").Single(b => b.TextContent.Contains("Void")).ClickAsync(new());
        await voiding;
    }

    private sealed class EntriesHandler(Guid company) : HttpMessageHandler
    {
        public List<TransactionDto> Entries { get; } = [];
        public int Deletes { get; private set; }
        public bool RefuseDelete { get; set; }

        /// <summary>Adds an entry of each type; "Void" adds a voided payment.</summary>
        public void Add(params string[] types) => Entries.AddRange(types.Select((type, i) =>
            new TransactionDto(Guid.CreateVersion7(), company, type == "Void" ? "PaymentIn" : type, "1", new DateOnly(2026, 12, i + 1), 100,
                Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, null, type == "Void" ? "Void" : "Posted",
                Guid.CreateVersion7(), DateTime.UtcNow)));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete)
            {
                Deletes++;
                return Task.FromResult(new HttpResponseMessage(RefuseDelete ? HttpStatusCode.Forbidden : HttpStatusCode.NoContent));
            }

            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/transactions", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Entries) }
                : new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
    }
}
