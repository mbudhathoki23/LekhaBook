using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>File checks shared by the picker, offline queue and upload endpoint.</summary>
public static class ReceiptContent
{
    public static string? Validate(string name, string type, long size, ValidationText? text = null)
    {
        if (size <= 0 || string.IsNullOrWhiteSpace(name))
        {
            return text?.Invoke("Transactions.Form.UploadFailed", name) ?? "A file is required.";
        }

        if (name.Length > BookFieldLimits.AttachmentName)
        {
            return text?.Invoke("Validation.TooLong", text("Validation.Field.Name"), BookFieldLimits.AttachmentName)
                ?? $"File name must be at most {BookFieldLimits.AttachmentName} characters.";
        }

        if (!UploadRules.IsAttachmentType(type))
        {
            return text?.Invoke("Attachments.UnsupportedType", name) ?? "File type not allowed. Use JPEG, PNG, WebP or PDF.";
        }

        return size > UploadRules.MaxAttachmentBytes
            ? text?.Invoke("Transactions.Form.FileTooLarge", name) ?? "File too large. Maximum 5 MB."
            : null;
    }

    /// <summary>Compare a seekable receipt with downloaded bytes without buffering a second copy of the file.</summary>
    public static async Task<bool> MatchesAsync(Stream stream, byte[] content, CancellationToken ct)
    {
        if (stream.Length != content.Length) return false;
        stream.Position = 0;
        var buffer = new byte[Math.Min(16 * 1024, content.Length)];
        var offset = 0;
        while (offset < content.Length)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0 || !buffer.AsSpan(0, read).SequenceEqual(content.AsSpan(offset, read))) return false;
            offset += read;
        }

        return true;
    }
}
