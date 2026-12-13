using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class AttachmentContentCacheTests
{
    private static readonly ApiResult<AttachmentFile> Download = new(new("bill.jpg", "image/jpeg", [1, 2, 3]), null, 200);
    private static readonly ApiResult<AttachmentFile> Offline = new(null, "Offline", 0);

    [Fact]
    public async Task An_immediate_failure_is_not_cached()
    {
        var files = new FakeAttachments(call => Task.FromResult(call == 1 ? Offline : Download));
        using var cache = new AttachmentContentCache(files);
        var company = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        Assert.False((await cache.GetAsync(company, id)).Ok);
        Assert.True((await cache.GetAsync(company, id)).Ok);
        Assert.Equal(2, files.Calls);
    }

    [Fact]
    public async Task A_faulted_download_can_be_retried()
    {
        var files = new FakeAttachments(call => call == 1
            ? Task.FromException<ApiResult<AttachmentFile>>(new IOException("File busy"))
            : Task.FromResult(Download));
        using var cache = new AttachmentContentCache(files);
        var company = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync(company, id));
        Assert.True((await cache.GetAsync(company, id)).Ok);
    }

    [Fact]
    public async Task Older_failed_request_cannot_remove_a_newer_result_after_invalidation()
    {
        var delayed = new TaskCompletionSource<ApiResult<AttachmentFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new FakeAttachments(call => call == 1 ? delayed.Task : Task.FromResult(Download));
        using var cache = new AttachmentContentCache(files);
        var company = Guid.CreateVersion7();
        var id = Guid.CreateVersion7();
        var first = cache.GetAsync(company, id);
        var second = cache.GetAsync(company, id);
        Assert.Equal(1, files.Calls);

        cache.Invalidate(company, id);
        Assert.True((await cache.GetAsync(company, id)).Ok);
        delayed.SetResult(Offline);
        Assert.False((await first).Ok);
        Assert.False((await second).Ok);
        Assert.True((await cache.GetAsync(company, id)).Ok);
        Assert.Equal(2, files.Calls);
    }

    [Fact]
    public async Task A_previous_sessions_pending_download_cannot_return_file_bytes()
    {
        var session = new FakeSession();
        var delayed = new TaskCompletionSource<ApiResult<AttachmentFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new FakeAttachments(call => call == 1 ? delayed.Task : Task.FromResult(Offline));
        using var cache = new AttachmentContentCache(files, session);
        var company = session.CurrentCompany.CompanyId;
        var id = Guid.CreateVersion7();
        var first = cache.GetAsync(company, id);
        await session.RefreshAsync();
        delayed.SetResult(Download);
        Assert.Null((await first).Value);
        Assert.Null((await cache.GetAsync(company, id)).Value);
        Assert.Equal(2, files.Calls);
    }

    [Fact]
    public async Task A_session_change_removes_the_rendered_thumbnail_and_closes_the_preview()
    {
        using var context = new Bunit.TestContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var session = new FakeSession();
        context.Services.AddSingleton<ISessionService>(session);
        context.Services.AddSingleton<IAttachmentService>(new FakeAttachments(_ => Task.FromResult(Download)));
        context.Services.AddRudhraLekhaUI();
        var dialogs = context.RenderComponent<MudDialogProvider>();
        var receipt = new AttachmentDto(Guid.CreateVersion7(), null, null, "bill.jpg", "image/jpeg", 3, null, DateTime.UtcNow);
        var image = context.RenderComponent<AttachmentImage>(p => p
            .Add(c => c.CompanyId, session.CurrentCompany.CompanyId)
            .Add(c => c.Attachment, receipt));
        image.WaitForAssertion(() => Assert.Single(image.FindAll("img")));
        var open = image.Find("button.attachment-thumb[type=button]");
        Assert.Contains(receipt.FileName, open.GetAttribute("aria-label"));
        open.Click();
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindAll(".attachment-preview-image")));

        await image.InvokeAsync(session.RefreshAsync);
        image.WaitForAssertion(() => Assert.Empty(image.FindAll("img")));
        dialogs.WaitForAssertion(() => Assert.Empty(dialogs.FindAll(".attachment-preview-image")));
    }
}
