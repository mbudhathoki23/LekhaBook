using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Layout;
using RudhraLekha.UI.Pages;
using RudhraLekha.UI.Pages.Companies;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class CompanyScreenTests : TestContext
{
    private readonly FakeSession _session = new(isLocalMode: true);
    private readonly CompanyHandler _api = new();
    private readonly Backup _backup = new();
    private readonly DownloadModule _download = new();
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;

    public CompanyScreenTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(_session, _api);
        var preferences = new FakePreferences();
        Services.AddSingleton<IBackupService>(_backup);
        Services.AddSingleton<IPlatformInfo>(preferences);
        Services.AddSingleton<IThemeService>(preferences);
        Services.AddSingleton<ILanguageService>(preferences);
        Services.AddSingleton<IJSRuntime>(_download);
        RenderComponent<MudPopoverProvider>();
        _dialogs = RenderComponent<MudDialogProvider>();
    }

    [Fact]
    public void Company_switcher_includes_the_visible_business_name_in_its_accessible_name()
    {
        var page = RenderComponent<CompanySwitcher>();
        var trigger = page.Find(".company-switcher button");
        Assert.Contains(_session.CompanyName, trigger.GetAttribute("aria-label"));
    }

    [Fact]
    public void Settings_menu_has_an_accessible_name()
    {
        var page = RenderComponent<Settings>();
        var menu = page.Find("[role=listbox]");
        Assert.False(string.IsNullOrWhiteSpace(menu.GetAttribute("aria-label")));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("user")]
    [InlineData("company")]
    [InlineData("permission")]
    public async Task A_backup_download_needs_the_original_company_user_and_export_right(string change)
    {
        var page = RenderComponent<Settings>();
        var export = page.FindComponents<MudButton>().Single(b =>
            b.Instance.Variant == Variant.Outlined && b.Instance.Color == Color.Primary);
        var saving = export.Find("button").ClickAsync(new());
        await _download.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (change == "company") await page.InvokeAsync(() => _session.SelectCompanyAsync(Guid.CreateVersion7()));
        if (change == "user") await page.InvokeAsync(_session.SwitchUser);
        if (change == "permission") _backup.IsAvailable = false;
        _download.Release.SetResult();
        await saving;

        if (change == "same") Assert.Equal("saved books", Assert.Single(_download.Files));
        else Assert.Empty(_download.Files);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("company")]
    [InlineData("user")]
    public async Task A_logo_confirmation_cannot_apply_after_changing_company_or_user(string change)
    {
        var company = _session.CurrentCompany.CompanyId;
        var page = RenderComponent<Settings>();
        var removal = page.Find(".settings-company button").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-dialog-actions button").Count));
        if (change == "company") await page.InvokeAsync(() => _session.SelectCompanyAsync(Guid.CreateVersion7()));
        if (change == "user") await page.InvokeAsync(_session.SwitchUser);
        _dialogs.FindAll(".mud-dialog-actions button").Last().Click();
        await removal;
        if (change == "same") Assert.Equal($"/api/companies/{company}/logo", Assert.Single(_api.Deleted));
        else Assert.Empty(_api.Deleted);
    }

    [Theory]
    [InlineData("too big")]
    [InlineData("unreadable")]
    [InlineData("ok")]
    public async Task The_restore_picker_handles_oversized_and_unreadable_files_without_losing_the_screen(string condition)
    {
        var page = RenderComponent<Settings>();
        var file = new BrowserFile
        {
            Name = "books.json",
            ContentType = "application/json",
            Size = condition == "too big" ? 20 * 1024 * 1024 + 1 : 2,
            Unavailable = condition == "unreadable",
        };
        var picker = page.FindComponents<InputFile>().Single(input => input.Find("input").Id == "backup-restore");
        await page.InvokeAsync(() => picker.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([file])));

        if (condition == "ok") Assert.Equal("{}", Assert.Single(_backup.Restores));
        else Assert.Empty(_backup.Restores);
        Assert.False(page.Find(".settings-company button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Creating_a_company_reads_the_logo_before_the_browser_picker_is_removed()
    {
        var page = NewCompany();
        var file = new BrowserFile();
        var picker = page.FindComponent<InputFile>();
        await page.InvokeAsync(() => picker.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([file])));
        Assert.Contains(file.Name, page.Markup);

        file.Unavailable = true;
        await page.Find("form").SubmitAsync();

        Assert.Equal(1, _api.Creates);
        Assert.Equal($"/api/companies/{_api.Created}/logo", Assert.Single(_api.Uploaded));
        Assert.Equal(_api.Created, _session.CurrentCompany.CompanyId);
        Assert.EndsWith("/dashboard", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pending_company_creation_ignores_repeat_submission_and_a_changed_user(bool leave)
    {
        var page = NewCompany();
        _api.Delay = true;
        var submit = page.Find("form").SubmitAsync();
        await _api.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (leave) await page.InvokeAsync(_session.SwitchUser);
        else await page.Find("form").SubmitAsync();
        _api.Release.SetResult();
        await submit;

        Assert.Equal(1, _api.Creates);
        Assert.Equal(!leave, _api.Created == _session.CurrentCompany.CompanyId);
        Assert.Equal(leave ? 0 : 1, _session.RefreshCalls);
    }

    [Fact]
    public async Task A_logo_storage_error_after_a_successful_create_does_not_require_another_company()
    {
        var page = NewCompany();
        _api.FailUpload = true;
        var picker = page.FindComponent<InputFile>();
        await page.InvokeAsync(() => picker.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([new BrowserFile()])));
        await page.Find("form").SubmitAsync();
        Assert.Equal(1, _api.Creates);
        Assert.Equal(_api.Created, _session.CurrentCompany.CompanyId);
        Assert.EndsWith("/dashboard", Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task The_previous_logo_disappears_while_the_next_company_is_loading()
    {
        _api.Logo = true;
        var page = RenderComponent<CompanyLogo>(p => p.Add(c => c.CompanyId, _session.CurrentCompany.CompanyId));
        page.WaitForAssertion(() => Assert.Single(page.FindAll("img")));
        _api.Delay = true;
        var loading = page.InvokeAsync(() => page.Instance.SetParametersAsync(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(CompanyLogo.CompanyId)] = Guid.CreateVersion7() })));
        await _api.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var remaining = page.FindAll("img").Count;
        _api.Release.SetResult();
        await loading;
        Assert.Equal(0, remaining);
        Assert.Single(page.FindAll("img"));
    }

    private IRenderedComponent<CreateCompany> NewCompany()
    {
        var page = RenderComponent<CreateCompany>();
        page.FindComponents<MudTextField<string>>().First().Find("input").Input("New shop");
        return page;
    }

    private sealed class CompanyHandler : HttpMessageHandler
    {
        public Guid Created { get; } = Guid.CreateVersion7();
        public int Creates { get; private set; }
        public List<string> Uploaded { get; } = [];
        public List<string> Deleted { get; } = [];
        public bool Delay { get; set; }
        public bool Logo { get; set; }
        public bool FailUpload { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Creates++;
                Started.TrySetResult();
                if (Delay && Creates == 1) await Release.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = JsonContent.Create(new CompanySummary(Created, "New shop", "Owner", [])),
                };
            }

            if (request.Method == HttpMethod.Get && Logo)
            {
                if (Delay)
                {
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(ct);
                }

                var content = new ByteArrayContent([1, 2, 3]);
                content.Headers.ContentType = new("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            if (request.Method == HttpMethod.Put)
            {
                if (FailUpload) throw new IOException("Logo storage is unavailable");
                await request.Content!.CopyToAsync(Stream.Null, ct);
                Uploaded.Add(path);
            }
            if (request.Method == HttpMethod.Delete) Deleted.Add(path);
            return new HttpResponseMessage(request.Method == HttpMethod.Get ? HttpStatusCode.NotFound : HttpStatusCode.NoContent);
        }
    }

    private sealed class BrowserFile : IBrowserFile
    {
        public string Name { get; init; } = "company.png";
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size { get; init; } = 2;
        public string ContentType { get; init; } = "image/png";
        public bool Unavailable { get; set; }

        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) =>
            Unavailable || Size > maxAllowedSize ? throw new IOException("Cannot read file") : new MemoryStream("{}"u8.ToArray());
    }

    private sealed class Backup : IBackupService
    {
        public bool IsAvailable { get; set; } = true;
        public List<string> Restores { get; } = [];
        public Task<ApiResult<string>> ExportCompanyJsonAsync(Guid companyId, CancellationToken ct = default) =>
            Task.FromResult(new ApiResult<string>("saved books", null, 200));

        public Task<ApiResult<CompanySummary>> ImportCompanyJsonAsync(string json, CancellationToken ct = default)
        {
            Restores.Add(json);
            return Task.FromResult(new ApiResult<CompanySummary>(new(Guid.CreateVersion7(), "Restored", "Owner", []), null, 201));
        }
    }
}
