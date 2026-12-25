using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using MudBlazor;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Pages.Transactions;

/// <summary>One instance per draft or saved entry. The form keys this component by company and entry.</summary>
public partial class TransactionAttachments
{
    [Parameter, EditorRequired] public Guid CompanyId { get; set; }
    [Parameter] public Guid? TransactionId { get; set; }

    /// <summary>The sales or purchase document the files belong to, instead of an entry.</summary>
    [Parameter] public Guid? InvoiceId { get; set; }

    /// <summary>Set for the files of a new document, which has no <see cref="InvoiceId"/> yet.</summary>
    [Parameter] public bool ForDocument { get; set; }

    [Parameter] public bool CanEdit { get; set; }
    [Parameter] public bool Saving { get; set; }
    [Parameter] public EventCallback<bool> BusyChanged { get; set; }

    /// <summary>Moves focus (and the page) to this section when it first shows.</summary>
    [Parameter] public bool FocusOnOpen { get; set; }

    private readonly List<CapturedDocument> _staged = [];
    private List<AttachmentDto> _attachments = [];
    private readonly CancellationTokenSource _lifetime = new();
    private Guid? _userId;
    private ElementReference _heading;
    private bool _uploading;
    private bool Current => !_lifetime.IsCancellationRequested && Session.IsSignedIn && !Session.IsLocked
        && Session.Me?.UserId == _userId && Session.CurrentCompany?.CompanyId == CompanyId;
    private bool Busy => _uploading || Saving;
    private Guid? SavedId => TransactionId ?? InvoiceId;
    private bool BelongsToDocument => ForDocument || InvoiceId is not null;
    private bool IsNew => SavedId is null;
    private int AttachmentCount => IsNew ? _staged.Count : _attachments.Count;

    private string FileSize(long bytes) =>
        bytes < 1024 ? Loc["Transactions.Attachment.SizeBytes", bytes]
        : bytes < 1024 * 1024 ? Loc["Transactions.Attachment.SizeKb", bytes / 1024]
        : Loc["Transactions.Attachment.SizeMb", bytes / (1024 * 1024)];

    protected override Task OnInitializedAsync()
    {
        _userId = Session.Me?.UserId;
        return SavedId is { } id ? RunAsync(() => ReloadAsync(id)) : Task.CompletedTask;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || !FocusOnOpen) return;
        try
        {
            await _heading.FocusAsync();
        }
        catch (Exception ex) when (BrowserInterop.IsUnavailable(ex))
        {
            // The page closed before the browser could move focus.
        }
    }

    private async Task ReloadAsync(Guid id)
    {
        if (!Current) return;
        var result = await (BelongsToDocument
            ? Attachments.GetAttachmentsAsync(CompanyId, invoiceId: id)
            : Attachments.GetAttachmentsAsync(CompanyId, id));
        if (Current) _attachments = result.Value ?? _attachments;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (Busy || !Current) return;

        _uploading = true;
        try
        {
            await BusyChanged.InvokeAsync(true);
            if (Current) await action();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // The picker closed after its owning page.
        }
        finally
        {
            _uploading = false;
            if (Current) await BusyChanged.InvokeAsync(false);
        }
    }

    private bool HasRoom(int count)
    {
        if (AttachmentCount + count <= UploadRules.MaxAttachmentsPerEntry)
        {
            return true;
        }

        Snackbar.Add(Loc["Transactions.Form.AttachmentMax"], Severity.Warning);
        return false;
    }

    private bool Accepts(string name, string type, long size)
    {
        var error = ReceiptContent.Validate(name, type, size, (key, args) => Loc[key, args]);
        if (error is null) return true;

        Snackbar.Add(error, Severity.Warning);
        return false;
    }

    private Task OnFilesSelected(InputFileChangeEventArgs e)
    {
        // GetMultipleFiles throws if the entire selection exceeds its limit.
        if (e.FileCount > UploadRules.MaxAttachmentsPerEntry)
        {
            Snackbar.Add(Loc["Transactions.Form.AttachmentMax"], Severity.Warning);
            return Task.CompletedTask;
        }

        var files = e.GetMultipleFiles(UploadRules.MaxAttachmentsPerEntry)
            .Where(f => Accepts(f.Name, f.ContentType, f.Size)).ToList();
        if (files.Count == 0 || !HasRoom(files.Count))
        {
            return Task.CompletedTask;
        }

        return RunAsync(async () =>
        {
            foreach (var file in files)
            {
                if (!Current) return;
                try
                {
                    await using var stream = file.OpenReadStream(UploadRules.MaxAttachmentBytes);
                    if (SavedId is { } id)
                    {
                        await UploadAsync(id, stream, file.Name, file.ContentType);
                    }
                    else
                    {
                        using var memory = new MemoryStream();
                        await stream.CopyToAsync(memory, _lifetime.Token);
                        if (!Current) return;
                        _staged.Add(new(file.Name, file.ContentType, memory.ToArray()));
                    }
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    Snackbar.Add(Loc["Transactions.Form.UploadFailed", file.Name], Severity.Error);
                }
            }

            if (SavedId is { } savedId)
            {
                await ReloadAsync(savedId);
            }
        });
    }

    private Task TakePhotoAsync() => AddCapturedAsync(Capture.TakePhotoAsync, "Attachments.CaptureFailed");

    private Task ScanAsync() => AddCapturedAsync(Capture.ScanPageAsync, "Attachments.ScanFailed");

    private Task AddCapturedAsync(Func<CancellationToken, Task<CapturedDocument?>> capture, string failedKey) =>
        !HasRoom(1) ? Task.CompletedTask : RunAsync(async () =>
        {
            try
            {
                var document = await capture(_lifetime.Token);
                if (!Current || document is null || !Accepts(document.FileName, document.ContentType, document.Content.LongLength))
                {
                    return;
                }

                if (SavedId is { } id)
                {
                    using var stream = new MemoryStream(document.Content, writable: false);
                    await UploadAsync(id, stream, document.FileName, document.ContentType);
                    await ReloadAsync(id);
                }
                else
                {
                    _staged.Add(document);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (Current) Snackbar.Add(Loc[failedKey], Severity.Warning);
            }
        });

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or HttpRequestException;

    private async Task<bool> UploadAsync(Guid id, Stream stream, string name, string type)
    {
        ApiResult<AttachmentDto> result;
        try
        {
            result = await (BelongsToDocument
                ? Attachments.UploadAttachmentAsync(CompanyId, stream, name, type, invoiceId: id)
                : Attachments.UploadAttachmentAsync(CompanyId, stream, name, type, id));
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            result = new(null, name, 0);
        }

        if (Current && !IsNew)
        {
            Snackbar.Add(result.Ok ? Loc["Transactions.Form.Uploaded", name] : Loc["Transactions.Form.UploadFailed", result.Error ?? name],
                result.Ok ? Severity.Success : Severity.Error);
        }

        return result.Ok;
    }

    /// <summary>The transaction or document is already saved. Only the failed files need to be reported.</summary>
    public async Task UploadStagedAsync(Guid savedId)
    {
        var failed = new List<string>();
        try
        {
            foreach (var file in _staged)
            {
                if (!Current) return;
                using var stream = new MemoryStream(file.Content, writable: false);
                if (!await UploadAsync(savedId, stream, file.FileName, file.ContentType))
                {
                    failed.Add(file.FileName);
                }
            }
        }
        finally
        {
            _staged.Clear();
        }

        if (Current && failed.Count > 0)
        {
            Snackbar.Add(Loc["Attachments.NotUploaded", string.Join(", ", failed)], Severity.Warning);
        }
    }

    private async Task DeleteAttachmentAsync(AttachmentDto attachment)
    {
        if (SavedId is not { } id || !CanEdit || Busy || !Current)
        {
            return;
        }

        var confirmed = await Dialogs.ShowMessageBoxAsync(
            Loc["Attachments.DeleteTitle"],
            Loc["Attachments.DeleteMessage", attachment.FileName],
            yesText: Loc["Common.Delete"], cancelText: Loc["Common.Cancel"]);
        if (confirmed != true || !CanEdit || !Current)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var result = await Attachments.DeleteAttachmentAsync(CompanyId, attachment.Id);
            if (result.Ok) Cache.Invalidate(CompanyId, attachment.Id);
            if (!Current) return;
            if (!result.Ok)
            {
                Snackbar.Add(result.Error ?? Loc["Attachments.DeleteFailed"], Severity.Error);
                return;
            }

            Snackbar.Add(Loc["Attachments.Deleted", attachment.FileName], Severity.Success);
            _attachments.RemoveAll(a => a.Id == attachment.Id);
            await ReloadAsync(id);
        });
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
