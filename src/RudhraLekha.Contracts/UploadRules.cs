namespace RudhraLekha.Contracts;

/// <summary>Formats and limits shared by the file pickers, the offline store and the API (D16).</summary>
public static class UploadRules
{
    public const long MaxLogoBytes = 2L * 1024 * 1024;
    public const long MaxAttachmentBytes = 5L * 1024 * 1024;
    public const int MaxAttachmentsPerEntry = 5;

    public const string Jpeg = "image/jpeg";
    private const string Png = "image/png";
    private const string WebP = "image/webp";
    private const string Pdf = "application/pdf";

    private static readonly string[] LogoTypes = [Jpeg, Png, WebP];
    private static readonly string[] AttachmentTypes = [.. LogoTypes, Pdf];

    public static string LogoAccept { get; } = string.Join(',', LogoTypes);
    public static string AttachmentAccept { get; } = string.Join(',', AttachmentTypes);

    public static bool IsLogoType(string? type) => LogoTypes.Contains(type, StringComparer.OrdinalIgnoreCase);

    public static bool IsAttachmentType(string? type) => AttachmentTypes.Contains(type, StringComparer.OrdinalIgnoreCase);

    public static string Extension(string contentType) => contentType.ToLowerInvariant() switch
    {
        Jpeg => ".jpg",
        Png => ".png",
        WebP => ".webp",
        Pdf => ".pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(contentType)),
    };
}
