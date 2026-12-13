using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Pages.Transactions;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class TransactionAttachmentsTests : TestContext
{
    private readonly FakeSession _session = new();
    private readonly Guid _company;
    private readonly Guid _entry = Guid.CreateVersion7();
    private readonly FakeAttachments _files = new();
    private readonly FakeCapture _capture = new();

    public TransactionAttachmentsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _company = _session.CurrentCompany.CompanyId;
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<ISessionService>(_session);
        Services.AddSingleton<IAttachmentService>(_files);
        Services.AddSingleton<IDocumentCapture>(_capture);
    }

    [Fact]
    public void Empty_receipts_and_overlong_names_do_not_consume_draft_slots()
    {
        var draft = RenderComponent<TransactionAttachments>(p => p.Add(c => c.CompanyId, _company));
        var empty = InputFileContent.CreateFromBinary([], "empty.pdf", contentType: "application/pdf");
        draft.FindComponent<InputFile>().UploadFiles(empty, Pdf(new string('a', 257) + ".pdf"), Pdf("valid.pdf"));
        draft.WaitForAssertion(() => Assert.Contains("valid.pdf", Assert.Single(draft.FindAll(".attachment-row")).TextContent));
    }

    [Fact]
    public async Task An_io_failure_after_save_warns_about_only_that_file_and_does_not_lose_the_next_receipt()
    {
        var snackbars = RenderComponent<MudSnackbarProvider>();
        _files.UploadError = name => name == "busy.pdf" ? new IOException("File busy") : null;
        var draft = RenderComponent<TransactionAttachments>(p => p.Add(c => c.CompanyId, _company));
        draft.FindComponent<InputFile>().UploadFiles(Pdf("busy.pdf"), Pdf("ok.pdf"));
        draft.WaitForAssertion(() => Assert.Equal(2, draft.FindAll(".attachment-row").Count));
        Assert.Empty(_files.Uploads);

        await draft.InvokeAsync(() => draft.Instance.UploadStagedAsync(_entry));
        await draft.InvokeAsync(() => draft.Instance.UploadStagedAsync(_entry));
        Assert.Equal(["busy.pdf", "ok.pdf"], _files.Uploads.Select(f => f.Name));
        Assert.Equal("ok.pdf", Assert.Single(_files.Saved).FileName);
        snackbars.WaitForAssertion(() => Assert.Contains("busy.pdf", snackbars.Markup));
        Assert.DoesNotContain("ok.pdf", snackbars.Markup);
    }

    [Fact]
    public async Task Camera_scanner_and_picker_share_a_draft_and_remove_does_not_upload()
    {
        var draft = RenderComponent<TransactionAttachments>(p => p.Add(c => c.CompanyId, _company));
        draft.FindComponent<InputFile>().UploadFiles(Pdf("skip.pdf"), Pdf("bill.pdf"));
        draft.WaitForAssertion(() => Assert.Equal(2, draft.FindAll(".attachment-row").Count));
        draft.Find(".attachment-row button").Click();
        draft.FindAll(".attachment-pickers button").ToArray()[0].Click();
        draft.FindAll(".attachment-pickers button").ToArray()[1].Click();
        Assert.Empty(_files.Uploads);

        await draft.InvokeAsync(() => draft.Instance.UploadStagedAsync(_entry));
        Assert.Equal(["bill.pdf", "photo.jpg", "scan.pdf"], _files.Uploads.Select(f => f.Name));
        Assert.All(_files.Uploads, f =>
        {
            Assert.Equal(_company, f.Company);
            Assert.Equal(_entry, f.Entry);
            Assert.NotEmpty(f.Content);
        });
    }

    [Fact]
    public void A_saved_entry_uploads_immediately_and_enforces_the_same_limit_for_scans()
    {
        var form = RenderComponent<TransactionAttachments>(p => p
            .Add(c => c.CompanyId, _company).Add(c => c.TransactionId, _entry).Add(c => c.CanEdit, true));
        var files = Enumerable.Range(0, UploadRules.MaxAttachmentsPerEntry).Select(i => Pdf($"file{i}.pdf")).ToArray();
        form.FindComponent<InputFile>().UploadFiles(files);
        form.WaitForAssertion(() => Assert.Equal(files.Length, form.FindAll(".attachment-row").Count));
        form.FindAll(".attachment-pickers button").ToArray()[1].Click();
        Assert.Equal(0, _capture.Scans);
        Assert.Equal(files.Length, _files.Uploads.Count);
    }

    [Fact]
    public void File_access_errors_on_an_existing_entry_do_not_abort_the_rest_of_the_selection()
    {
        var snackbars = RenderComponent<MudSnackbarProvider>();
        _files.UploadError = name => name == "busy.pdf" ? new UnauthorizedAccessException("Access denied") : null;
        var form = RenderComponent<TransactionAttachments>(p => p
            .Add(c => c.CompanyId, _company).Add(c => c.TransactionId, _entry).Add(c => c.CanEdit, true));
        form.FindComponent<InputFile>().UploadFiles(Pdf("busy.pdf"), Pdf("ok.pdf"));
        form.WaitForAssertion(() => Assert.Equal("ok.pdf", form.Find(".attachment-name").TextContent));
        snackbars.WaitForAssertion(() => Assert.Contains("busy.pdf", snackbars.Markup));
        Assert.False(form.Find("#attachment-files").HasAttribute("disabled"));
    }

    [Fact]
    public void Read_only_entries_have_no_file_inputs()
    {
        var form = RenderComponent<TransactionAttachments>(p => p
            .Add(c => c.CompanyId, _company).Add(c => c.TransactionId, _entry));
        Assert.Empty(form.FindAll(".attachment-pickers"));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("closed")]
    [InlineData("user")]
    [InlineData("company")]
    public async Task A_photo_is_only_sent_from_the_entry_that_started_the_capture(string change)
    {
        _capture.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = RenderComponent<MudPaper>(p => p.AddChildContent<TransactionAttachments>(p => p
            .Add(c => c.CompanyId, _company).Add(c => c.TransactionId, _entry).Add(c => c.CanEdit, true)));
        var page = host.FindComponent<TransactionAttachments>();
        var pending = page.Find(".attachment-pickers button").ClickAsync(new());
        await _capture.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "closed") host.SetParametersAndRender(p => p.AddChildContent(string.Empty));
        if (change == "user") await page.InvokeAsync(_session.SwitchUser);
        if (change == "company") await page.InvokeAsync(() => _session.SelectCompanyAsync(Guid.CreateVersion7()));
        _capture.Pending.SetResult(new CapturedDocument("receipt.jpg", "image/jpeg", [1, 2, 3]));
        await pending;

        if (change == "same") Assert.Equal(_entry, Assert.Single(_files.Uploads).Entry);
        else Assert.Empty(_files.Uploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_proof_requires_a_current_confirmation(bool changeUser)
    {
        var id = Guid.CreateVersion7();
        _files.Saved.Add(new(id, _entry, null, "receipt.pdf", "application/pdf", 4, null, DateTime.UtcNow));
        var dialogs = RenderComponent<MudDialogProvider>();
        var page = RenderComponent<TransactionAttachments>(p => p
            .Add(c => c.CompanyId, _company).Add(c => c.TransactionId, _entry).Add(c => c.CanEdit, true));
        var pending = page.Find(".attachment-row button.mud-error-text").ClickAsync(new());
        dialogs.WaitForAssertion(() => Assert.Equal(2, dialogs.FindAll(".mud-dialog-actions button").Count));
        if (changeUser) await page.InvokeAsync(_session.SwitchUser);
        dialogs.FindAll(".mud-dialog-actions button").Last().Click();
        await pending;

        if (changeUser) Assert.Empty(_files.Deletes);
        else Assert.Equal(id, Assert.Single(_files.Deletes));
    }

    private static InputFileContent Pdf(string name) =>
        InputFileContent.CreateFromBinary([1, 2, 3], name, contentType: "application/pdf");
}
