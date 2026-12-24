using RudhraLekha.Client;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>
/// Offline-first attachments for MAUI: saves to device storage immediately and queues upload
/// via DeviceSyncEngine in Online-Synced Mode; reads from local disk first with online fallback + caching.
/// </summary>
public sealed class SqliteAttachmentService(
    LocalBooksStore store,
    ApiAttachmentService remote,
    ISessionService session,
    IConnectivityService connectivity,
    ISyncService sync,
    TimeProvider? clock = null) : IAttachmentService
{
    private readonly DeviceRules _rules = new(session, store, clock ?? TimeProvider.System);

    private Guid CurrentUserId => session.Me?.UserId ?? UserDatabaseFactory.LocalOfflineUserId;
    private bool PendingUpload => !session.IsLocalMode;

    public Task<ApiResult<AttachmentDto>> CapturePhotoAsync(Guid companyId, Guid? transactionId = null, CancellationToken ct = default) =>
        Task.FromResult(new ApiResult<AttachmentDto>(null, "Use IDocumentCapture + UploadAttachmentAsync.", 0));

    public Task<ApiResult<AttachmentDto>> PickAsync(Guid companyId, Guid? transactionId = null, CancellationToken ct = default) =>
        Task.FromResult(new ApiResult<AttachmentDto>(null, "Use IDocumentCapture + UploadAttachmentAsync.", 0));

    public async Task<ApiResult<AttachmentDto>> UploadAttachmentAsync(
        Guid companyId, Stream fileStream, string fileName, string contentType, Guid? transactionId = null, Guid? invoiceId = null, CancellationToken ct = default)
    {
        if (transactionId is null == invoiceId is null)
        {
            return new(null, "A transaction is required for attachments.", 400);
        }

        var user = CurrentUserId;
        // Adding or removing proof changes the entry, so it needs the same right as editing it.
        if (await CheckEditAsync(companyId, transactionId, invoiceId) is { } denied)
        {
            return new(null, denied, 403);
        }

        var bytes = await DeviceUpload.ReadAsync(fileStream, UploadRules.MaxAttachmentBytes, ct);
        if (bytes is null) return new(null, "File too large.", 413);
        if (user != CurrentUserId) return new(null, "The active user has changed.", 403);

        var saved = await store.SaveLocalAttachmentAsync(
            companyId, transactionId, fileName, contentType, bytes, user, PendingUpload, invoiceId, ct);
        return saved.AfterWrite(sync, PendingUpload);
    }

    public async Task<ApiResult<List<AttachmentDto>>> GetAttachmentsAsync(
        Guid companyId, Guid? transactionId = null, Guid? invoiceId = null, CancellationToken ct = default)
    {
        if (invoiceId is { } document)
        {
            var invoice = await store.GetInvoiceAsync(companyId, document, _rules.VisibleInvoiceKinds(companyId), ct);
            return invoice.Ok
                ? (await store.GetInvoiceAttachmentsAsync(companyId, document, ct)).ToApi()
                : new(null, invoice.Error, invoice.StatusCode);
        }

        var visible = _rules.VisibleTransactionTypes(companyId);
        if (transactionId is { } entryId)
        {
            var entry = await store.GetTransactionAsync(companyId, entryId, visible, ct);
            if (!entry.Ok) return new(null, entry.Error, entry.StatusCode);
        }

        var r = await store.GetVisibleAttachmentsAsync(companyId, transactionId, visible, ct);
        return r.ToApi();
    }

    public async Task<ApiResult<bool>> DeleteAttachmentAsync(Guid companyId, Guid attachmentId, CancellationToken ct = default)
    {
        if (await store.AttachmentParentAsync(companyId, attachmentId, ct) is not { } parent)
        {
            return new(false, "Not found.", 404);
        }

        if (await CheckEditAsync(companyId, parent.TransactionId, parent.InvoiceId) is { } denied)
        {
            return new(false, denied, 403);
        }

        var r = await store.DeleteAttachmentAsync(companyId, attachmentId, CurrentUserId, enqueueOutbox: !session.IsLocalMode, ct);
        return r.AfterWrite(sync, !session.IsLocalMode);
    }

    public async Task<ApiResult<AttachmentFile>> GetContentAsync(Guid companyId, Guid attachmentId, CancellationToken ct = default)
    {
        if (!DeviceRules.IsMember(session, companyId)) return new(null, "You are not a member of this company.", 403);
        if (await store.AttachmentParentAsync(companyId, attachmentId, ct) is { } parent)
        {
            var (error, status) = await CheckViewAsync(companyId, parent.TransactionId, parent.InvoiceId, ct);
            if (error is not null) return new(null, error, status);
            if (await store.TryReadLocalAttachmentFileAsync(companyId, attachmentId, ct) is { } localFile)
            {
                return new(localFile, null, 200);
            }
        }

        if (session.IsLocalMode || !connectivity.IsOnline)
        {
            return new(null, "This file is not cached offline yet. Connect to the internet to download it.", 0);
        }

        var downloaded = await remote.GetContentAsync(companyId, attachmentId, ct);
        if (downloaded.Ok && downloaded.Value is { } file)
        {
            await store.CacheDownloadedAttachmentAsync(companyId, attachmentId, file.FileName, file.Content, ct);
        }
        return downloaded;
    }

    private Task<string?> CheckEditAsync(Guid companyId, Guid? transactionId, Guid? invoiceId) => invoiceId is { } document
        ? _rules.ChangeInvoiceAsync(companyId, document, EntryAction.Edit)
        : _rules.ChangeEntryAsync(companyId, transactionId!.Value, EntryAction.Edit);

    private async Task<(string? Error, int Status)> CheckViewAsync(Guid companyId, Guid? transactionId, Guid? invoiceId, CancellationToken ct)
    {
        if (invoiceId is { } document)
        {
            var invoice = await store.GetInvoiceAsync(companyId, document, _rules.VisibleInvoiceKinds(companyId), ct);
            return (invoice.Error, invoice.StatusCode);
        }

        var entry = await store.GetTransactionAsync(companyId, transactionId ?? Guid.Empty, _rules.VisibleTransactionTypes(companyId), ct);
        return (entry.Error, entry.StatusCode);
    }
}
