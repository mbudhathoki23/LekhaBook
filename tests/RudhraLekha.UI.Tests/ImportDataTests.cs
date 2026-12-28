using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Pages.Import;

namespace RudhraLekha.UI.Tests;

public sealed class ImportDataTests : ComponentTestContext
{
    private readonly FakeSession _session = new();
    private readonly List<string> _writes = [];
    private ImportFileDto _preview = new("csv", [new ImportTableDto("Contacts", [["Name"], ["Hari"]])]);
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;

    public ImportDataTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(_session, new PreviewHandler(_session.CurrentCompany.CompanyId, _writes, () => _preview));
        Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
    }

    [Theory]
    [InlineData("same")]
    [InlineData("company")]
    [InlineData("user")]
    [InlineData("disposed")]
    public async Task A_confirmation_belongs_to_the_open_preview_and_its_company(string change)
    {
        var host = Render<MudPaper>(p => p.AddChildContent<ImportData>());
        var page = host.FindComponent<ImportData>();
        var company = _session.CurrentCompany.CompanyId;
        var file = InputFileContent.CreateFromBinary("Name\nHari"u8.ToArray(), "contacts.csv", contentType: "text/csv");
        page.FindComponent<InputFile>().UploadFiles(file);
        page.WaitForAssertion(() => Assert.Contains("Hari", page.Find(".import-scroll").TextContent));
        var pending = page.Find(".import-actions button").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-dialog-actions button").Count));

        if (change == "company") await page.InvokeAsync(() => _session.SelectCompanyAsync(Guid.CreateVersion7()));
        if (change == "user") await page.InvokeAsync(_session.SwitchUser);
        if (change == "disposed")
        {
            host.Render(p => p.AddChildContent(string.Empty));
            Assert.Empty(host.FindComponents<ImportData>());
        }

        _dialogs.FindAll(".mud-dialog-actions button").Last().Click();
        await pending;

        if (change == "same") Assert.Equal($"/api/companies/{company}/parties", Assert.Single(_writes));
        else Assert.Empty(_writes);
    }

    /// <summary>
    /// Android compares a file's type, never its name, and greys out the rest. These are the types it gives each format.
    /// The names stay for browsers on computers, where some files have no known type.
    /// </summary>
    [Theory]
    [InlineData(".csv", "text/comma-separated-values")]
    [InlineData(".csv", "text/csv")]
    [InlineData(".tsv", "text/tab-separated-values")]
    [InlineData(".txt", "text/plain")]
    [InlineData(".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData(".xls", "application/vnd.ms-excel")]
    [InlineData(".html", "text/html")]
    [InlineData(".htm", "text/html")]
    [InlineData(".pdf", "application/pdf")]
    public void The_picker_lists_each_format_by_name_and_by_type(string extension, string type)
    {
        var accepted = Render<ImportData>().Find("#import-file").GetAttribute("accept")!.Split(',');

        Assert.Contains(extension, accepted);
        Assert.Contains(type, accepted);
    }

    [Fact]
    public void A_preview_with_no_sheets_shows_an_error_and_accepts_the_next_file()
    {
        var page = Render<ImportData>();
        var file = InputFileContent.CreateFromBinary([1], "contacts.csv", contentType: "text/csv");
        _preview = new ImportFileDto("csv", []);
        page.FindComponent<InputFile>().UploadFiles(file);
        page.WaitForAssertion(() => Assert.NotEmpty(page.Find("[role=alert]").TextContent.Trim()));
        Assert.Empty(page.FindAll(".import-actions"));
        _preview = new ImportFileDto("csv", [new ImportTableDto("Contacts", [["Name"], ["Raj"]])]);
        page.FindComponent<InputFile>().UploadFiles(file);
        page.WaitForAssertion(() => Assert.Contains("Raj", page.Find(".import-scroll").TextContent));
    }

    private sealed class PreviewHandler(Guid company, List<string> writes, Func<ImportFileDto> preview) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/import/preview", StringComparison.Ordinal))
            {
                return Json(preview());
            }

            if (request.Method == HttpMethod.Post)
            {
                writes.Add(path);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return path == $"/api/companies/{company}"
                ? Json(new CompanyDetails(company, "Himalaya Traders", null, null, null, null, "AD", "NPR", "UTC", 1))
                : Json(Array.Empty<object>());
        }

        private static Task<HttpResponseMessage> Json<T>(T value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
    }
}
