using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

internal sealed class FakeAttachments(Func<int, Task<ApiResult<AttachmentFile>>>? read = null) : IAttachmentService
{
    public int Calls { get; private set; }
    public List<(Guid Company, Guid? Entry, string Name, byte[] Content)> Uploads { get; } = [];
    public List<Guid> Deletes { get; } = [];
    public List<AttachmentDto> Saved { get; } = [];
    public Func<string, Exception?>? UploadError { get; set; }

    public Task<ApiResult<AttachmentFile>> GetContentAsync(Guid companyId, Guid attachmentId, CancellationToken ct = default) =>
        read?.Invoke(++Calls) ?? throw new NotSupportedException();

    public async Task<ApiResult<AttachmentDto>> UploadAttachmentAsync(Guid companyId, Stream fileStream, string fileName,
        string contentType, Guid? transactionId = null, Guid? invoiceId = null, CancellationToken ct = default)
    {
        using var copy = new MemoryStream();
        await fileStream.CopyToAsync(copy, ct);
        Uploads.Add((companyId, transactionId ?? invoiceId, fileName, copy.ToArray()));
        if (UploadError?.Invoke(fileName) is { } error)
        {
            throw error;
        }

        var dto = new AttachmentDto(Guid.CreateVersion7(), transactionId, null, fileName, contentType, copy.Length, null, DateTime.UtcNow, invoiceId);
        Saved.Add(dto);
        return new(dto, null, 201);
    }

    public Task<ApiResult<List<AttachmentDto>>> GetAttachmentsAsync(
        Guid companyId, Guid? transactionId = null, Guid? invoiceId = null, CancellationToken ct = default) =>
        Task.FromResult(new ApiResult<List<AttachmentDto>>(Saved.Where(a => a.TransactionId == transactionId && a.InvoiceId == invoiceId).ToList(), null, 200));

    public Task<ApiResult<AttachmentDto>> CapturePhotoAsync(Guid companyId, Guid? transactionId = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<ApiResult<AttachmentDto>> PickAsync(Guid companyId, Guid? transactionId = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<ApiResult<bool>> DeleteAttachmentAsync(Guid companyId, Guid attachmentId, CancellationToken ct = default)
    {
        Deletes.Add(attachmentId);
        Saved.RemoveAll(a => a.Id == attachmentId);
        return Task.FromResult(new ApiResult<bool>(true, null, 204));
    }
}
