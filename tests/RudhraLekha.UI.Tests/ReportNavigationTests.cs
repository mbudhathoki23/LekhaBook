using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Pages;
using RudhraLekha.UI.Pages.Reports;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class ReportNavigationTests : TestContext
{
    private readonly DownloadModule _module = new();
    private readonly ReportHandler _books;
    private readonly NavigationManager _navigation;

    public ReportNavigationTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var session = new FakeSession(calendar: "AD");
        _books = new ReportHandler(session.CurrentCompany.CompanyId);
        Services.AddTestBooks(session, _books);
        Services.AddSingleton<IPlatformInfo>(new Desktop());
        Services.AddSingleton<IJSRuntime>(_module);
        _navigation = Services.GetRequiredService<NavigationManager>();
        RenderComponent<MudPopoverProvider>();
    }

    [Fact]
    public Task Switching_between_day_book_and_all_entries_keeps_the_latest_rows_and_csv() =>
        SwitchAsync<EntriesReport>("reports/day-book", "reports/all-entries", "transactions");

    [Fact]
    public Task Switching_between_bank_and_cash_keeps_the_latest_statement_and_csv() =>
        SwitchAsync<AccountReport>("reports/bank", "reports/cash", "accounts");

    [Fact]
    public Task Switching_between_expenses_and_income_keeps_the_latest_entries() =>
        SwitchAsync<CategoryEntries>("expenses", "income", "transactions", csv: false);

    [Theory]
    [InlineData("menu")]
    [InlineData("user")]
    [InlineData("same")]
    public async Task An_expense_category_dialog_only_saves_for_the_original_page(string change)
    {
        _navigation.NavigateTo("expenses");
        var dialogs = RenderComponent<MudDialogProvider>();
        var page = RenderComponent<CategoryEntries>();
        var pending = page.Find("button.add-category").ClickAsync(new());
        dialogs.WaitForAssertion(() => Assert.Equal(2, dialogs.FindAll(".mud-dialog-actions button").Count));
        dialogs.FindComponent<MudTextField<string>>().Find("input").Input("Travel");
        if (change == "menu")
        {
            await page.InvokeAsync(() => _navigation.NavigateTo("income"));
            page.SetParametersAndRender();
        }

        if (change == "user")
        {
            var session = Assert.IsType<FakeSession>(Services.GetRequiredService<ISessionService>());
            await page.InvokeAsync(session.SwitchUser);
        }

        // MudBlazor may already have dismissed a modal on a URL change.
        dialogs.FindAll(".mud-dialog-actions button").LastOrDefault()?.Click();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(change == "same" ? 1 : 0, _books.Created);
    }

    private async Task SwitchAsync<T>(string first, string second, string pause, bool csv = true) where T : ComponentBase
    {
        _navigation.NavigateTo(first);
        var page = RenderComponent<T>();
        page.WaitForAssertion(() => Assert.Contains("Original", page.Markup));

        _books.Hold = pause;
        await page.InvokeAsync(() => _navigation.NavigateTo(second));
        var pending = page.InvokeAsync(() => page.Instance.SetParametersAsync(ParameterView.Empty));
        await _books.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await page.InvokeAsync(() => _navigation.NavigateTo(first));
        page.SetParametersAndRender();
        page.WaitForAssertion(() => Assert.Contains("Current", page.Markup));
        _books.Release.SetResult();
        await pending;

        Assert.DoesNotContain("Stale", page.Markup);
        Assert.Contains("Current", page.Markup);
        if (csv)
        {
            var export = page.FindComponent<ReportHeader>().Instance.Csv!();
            Assert.Contains("Current", export);
            Assert.DoesNotContain("Stale", export);
        }
    }

    [Fact]
    public void The_all_parties_report_and_csv_show_receivables_and_payables_on_separate_sides()
    {
        _navigation.NavigateTo("reports/all-parties");
        var page = RenderComponent<PartiesReport>();
        page.WaitForAssertion(() => Assert.Contains("Himal Retail", page.Markup));
        Assert.Contains("Mountain Supply", page.Markup);
        var csv = page.FindComponent<ReportHeader>().Instance.Csv!();
        var customer = Assert.Single(csv.Split('\n'), row => row.Contains("Himal Retail", StringComparison.Ordinal));
        var supplier = Assert.Single(csv.Split('\n'), row => row.Contains("Mountain Supply", StringComparison.Ordinal));
        Assert.Contains("120", customer.Split(',')[2]);
        Assert.Contains("45", supplier.Split(',')[3]);
        Assert.DoesNotContain("-45", supplier);
    }

    [Fact]
    public void Income_and_expenses_export_the_visible_category_and_amount()
    {
        _navigation.NavigateTo("reports/income-expense");
        var page = RenderComponent<IncomeExpenseReport>();
        page.WaitForAssertion(() => Assert.Contains("Tea", page.Markup));
        var export = page.FindComponent<ReportHeader>().Instance.Csv!();
        Assert.Contains("Tea", export);
        Assert.Contains("145", export);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("user")]
    [InlineData("company")]
    [InlineData("report")]
    public async Task A_delayed_browser_download_belongs_to_the_requested_report(string change)
    {
        var session = Assert.IsType<FakeSession>(Services.GetRequiredService<ISessionService>());
        var page = RenderComponent<ReportHeader>(p => p.Add(c => c.Title, "Bank")
            .Add(c => c.FileName, "bank").Add(c => c.Csv, () => "Original").Add(c => c.ShowPeriod, false));
        var pending = page.Find(".report-csv").ClickAsync(new());
        await _module.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "user") await page.InvokeAsync(session.SwitchUser);
        if (change == "company") await page.InvokeAsync(() => session.SelectCompanyAsync(Guid.CreateVersion7()));
        if (change == "report")
        {
            page.SetParametersAndRender(p => p.Add(c => c.FileName, "cash").Add(c => c.Csv, () => "Other"));
        }

        _module.Release.SetResult();
        await pending;

        if (change == "same") Assert.Equal("Original", Assert.Single(_module.Files));
        else Assert.Empty(_module.Files);
    }

    [Fact]
    public async Task Closing_a_report_during_browser_disconnect_does_not_abort_the_circuit()
    {
        _module.Release.SetResult();
        _module.CancelDisposal = true;
        var page = RenderComponent<ReportHeader>(p => p.Add(c => c.Title, "Bank")
            .Add(c => c.FileName, "bank").Add(c => c.Csv, () => "Contents").Add(c => c.ShowPeriod, false));

        await page.Find(".report-csv").ClickAsync(new());
        await page.Instance.DisposeAsync();
        Assert.Equal("Contents", Assert.Single(_module.Files));
    }

    [Fact]
    public async Task An_interrupted_report_export_warns_and_can_be_retried_from_the_same_screen()
    {
        var messages = RenderComponent<MudSnackbarProvider>();
        _module.Release.SetResult();
        _module.FailDownload = true;
        var page = RenderComponent<ReportHeader>(p => p.Add(c => c.Title, "Bank")
            .Add(c => c.FileName, "bank").Add(c => c.Csv, () => "Contents").Add(c => c.ShowPeriod, false));

        await page.Find(".report-csv").ClickAsync(new());
        messages.WaitForAssertion(() => Assert.NotEmpty(messages.FindAll(".mud-snackbar")));
        Assert.Empty(_module.Files);
        _module.FailDownload = false;
        await page.Find(".report-csv").ClickAsync(new());
        Assert.Equal("Contents", Assert.Single(_module.Files));
    }

    private sealed class Desktop : IPlatformInfo
    {
        public string Platform => "Web";
        public string FormFactor => "Desktop";
    }

    private sealed class ReportHandler(Guid company) : HttpMessageHandler
    {
        private readonly Guid _category = Guid.CreateVersion7();
        private readonly Guid _bank = Guid.CreateVersion7();
        public int Created { get; private set; }
        public string? Hold { get; set; }
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/companies/{company}")
            {
                return Json(new CompanyDetails(company, "Shop", null, null, null, null, "AD", "NPR", "UTC", 1));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/categories", StringComparison.Ordinal))
            {
                Created++;
                return Json(new CategoryDto(Guid.CreateVersion7(), "Travel", "Expense"));
            }

            var name = Requested.Task.IsCompleted ? "Current" : "Original";
            var resource = path.Split('/')[^1];
            if (Hold == resource)
            {
                Hold = null;
                Requested.SetResult();
                await Release.Task.WaitAsync(cancellationToken);
                name = "Stale";
            }

            return resource switch
            {
                "accounts" => Json(new[] { new MoneyAccountDto(_bank, $"{name} bank", "Bank", null, null, 0, null, false, 0) }),
                "ledger" => Json(new LedgerDto(_bank, 0, null, [], 0)),
                "transactions" => Json(new[] { new TransactionDto(Guid.CreateVersion7(), company, "Expense", "1",
                    DateOnly.FromDateTime(DateTime.UtcNow), 145, _bank, _category, $"{name} purchase", null, null, "Posted",
                    Guid.CreateVersion7(), DateTime.UtcNow) }),
                "categories" => Json(new[] { new CategoryDto(_category, "Tea", "Expense") }),
                "parties" => Json<PartyDto[]>([
                    new(Guid.CreateVersion7(), "Himal Retail", "Customer", null, null, null, null, null, null,
                        0, "ToReceive", null, 120, DateTime.UtcNow),
                    new(Guid.CreateVersion7(), "Mountain Supply", "Supplier", null, null, null, null, null, null,
                        0, "ToGive", null, -45, DateTime.UtcNow),
                ]),
                "party-categories" => Json(Array.Empty<PartyCategoryDto>()),
                _ => throw new InvalidOperationException(path),
            };
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
