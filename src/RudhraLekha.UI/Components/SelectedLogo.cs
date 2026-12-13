using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Components;

/// <summary>Read from the live picker before the form removes it or the browser replaces the selection.</summary>
internal sealed record SelectedLogo(string Name, string ContentType, byte[] Content)
{
    public static async Task<(SelectedLogo? Logo, string? Error)> ReadAsync(IBrowserFile file, IStringLocalizer<SharedResource> text)
    {
        if (!UploadRules.IsLogoType(file.ContentType)) return (null, text["Logo.UnsupportedType"]);
        if (file.Size > UploadRules.MaxLogoBytes) return (null, text["Logo.TooLarge", file.Name]);
        if (file.Size <= 0) return (null, text["Logo.Failed"]);

        try
        {
            await using var stream = file.OpenReadStream(UploadRules.MaxLogoBytes);
            var bytes = new byte[file.Size];
            await stream.ReadExactlyAsync(bytes);
            return (new(file.Name, file.ContentType, bytes), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JSException)
        {
            return (null, text["Logo.Failed"]);
        }
    }

    public async Task<ApiResult<bool>> UploadAsync(ICompanyApi api, Guid companyId, IStringLocalizer<SharedResource> text)
    {
        try
        {
            using var stream = new MemoryStream(Content, writable: false);
            return await api.UploadLogoAsync(companyId, stream, Name, ContentType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, text["Logo.Failed"], 0);
        }
    }
}
