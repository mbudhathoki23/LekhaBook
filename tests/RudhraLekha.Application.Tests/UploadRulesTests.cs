using RudhraLekha.Contracts;

namespace RudhraLekha.Application.Tests;

public sealed class UploadRulesTests
{
    [Theory]
    [InlineData("image/jpeg", ".jpg", true)]
    [InlineData("image/png", ".png", true)]
    [InlineData("image/webp", ".webp", true)]
    [InlineData("application/pdf", ".pdf", false)]
    public void The_picker_and_upload_agree_on_supported_types(string type, string extension, bool logo)
    {
        Assert.Contains(type, UploadRules.AttachmentAccept.Split(','));
        Assert.Equal(logo, UploadRules.LogoAccept.Split(',').Contains(type));
        var upper = type.ToUpperInvariant();
        Assert.True(UploadRules.IsAttachmentType(upper));
        Assert.Equal(logo, UploadRules.IsLogoType(upper));
        Assert.Equal(extension, UploadRules.Extension(upper));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("image/heic")]
    [InlineData("image/svg+xml")]
    [InlineData("image/jpeg; charset=utf-8")]
    public void Unlisted_formats_are_rejected_by_both_pickers(string? type)
    {
        Assert.False(UploadRules.IsAttachmentType(type));
        Assert.False(UploadRules.IsLogoType(type));
    }
}
