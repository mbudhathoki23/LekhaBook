using RudhraLekha.Application;
using RudhraLekha.Client;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;

namespace RudhraLekha.Offline;

/// <summary>
/// Reconcile receipts after an interrupted upload. Name and length narrow the search, but two different
/// photos can share both. Each server file may satisfy only one local receipt in this run.
/// </summary>
internal sealed class ReceiptUploader(Guid companyId, ApiAttachmentService remote, HashSet<Guid> known)
{
    private readonly Dictionary<Guid, List<AttachmentDto>> _receipts = [];

    public async Task<AttachmentDto?> UploadAsync(LocalAttachmentToUpload file, CancellationToken ct)
    {
        if (!File.Exists(file.LocalPath)) return null;
        if (!_receipts.TryGetValue(Parent(file), out var receipts))
        {
            var listing = await remote.GetAttachmentsAsync(companyId, file.TransactionId, file.InvoiceId, ct);
            if (!listing.Ok || listing.Value is null) return null;
            receipts = listing.Value;
            _receipts.Add(Parent(file), receipts);
        }

        // On Windows a user can remove the receipt while the request is in flight.
        await using var stream = File.Open(file.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        foreach (var candidate in receipts)
        {
            if ((known.Contains(candidate.Id) && candidate.Id != file.AttachmentId)
                || candidate.FileName != file.FileName || candidate.SizeBytes != stream.Length)
            {
                continue;
            }

            var download = await remote.GetContentAsync(companyId, candidate.Id, ct);
            if (!download.Ok || download.Value is null) return null;
            if (await ReceiptContent.MatchesAsync(stream, download.Value.Content, ct))
            {
                known.Add(candidate.Id);
                return candidate;
            }
        }

        stream.Position = 0;
        var result = await remote.UploadReceiptAsync(companyId, file.TransactionId, file.InvoiceId, file.AttachmentId, stream,
            file.FileName, file.ContentType, ct);
        if (!result.Ok || result.Value is null) return null;
        known.Add(result.Value.Id);
        return result.Value;
    }

    private static Guid Parent(LocalAttachmentToUpload file) => (file.TransactionId ?? file.InvoiceId)!.Value;
}
