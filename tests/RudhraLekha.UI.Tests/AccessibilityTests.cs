using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Utilities;
using RudhraLekha.UI.Layout;
using RudhraLekha.UI.Pages.Account;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class AccessibilityTests : ComponentTestContext
{
    [Fact]
    public void Inline_account_links_are_recognizable_without_color()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<ISessionService>(new FakeSession());
        Services.AddSingleton<IDeviceUnlock, UnsupportedDeviceUnlock>();
        Services.AddSingleton<IConnectivityService>(new ManualSync(SyncState.Synced));
        Renderer.SetRendererInfo(new RendererInfo("Test", isInteractive: true));

        Assert.Equal(Underline.Always, Render<SignUp>().FindComponent<MudLink>().Instance.Underline);
        Assert.Equal(Underline.Always, Render<SignIn>().FindComponent<MudLink>().Instance.Underline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Small_text_and_status_chips_remain_readable_in_both_themes(bool dark)
    {
        Palette palette = dark ? AppTheme.Theme.PaletteDark : AppTheme.Theme.PaletteLight;
        var colors = new (MudColor Fill, MudColor Text)[]
        {
            (palette.Primary, palette.PrimaryContrastText),
            (palette.Secondary, palette.SecondaryContrastText),
            (palette.Success, palette.SuccessContrastText),
            (palette.Error, palette.ErrorContrastText),
            (palette.Warning, palette.WarningContrastText),
            (palette.Info, palette.InfoContrastText)
        };
        CheckContrast(palette.AppbarText, palette.AppbarBackground);
        CheckContrast(palette.DrawerText, palette.DrawerBackground);
        CheckContrast(palette.TextPrimary, palette.Background);
        foreach (var surface in new[] { palette.Background, palette.Surface })
        {
            CheckContrast(palette.TextSecondary, surface);
            foreach (var (fill, _) in colors) CheckContrast(fill, surface);
        }

        foreach (var (fill, text) in colors) CheckContrast(text, fill);
    }

    private static void CheckContrast(MudColor text, MudColor background)
    {
        // Relative luminance in linear sRGB, after blending translucent text over its background.
        static double Linear(double channel)
        {
            var value = channel / 255;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        double Blend(byte fg, byte bg) => Linear(bg + (fg - bg) * text.APercentage);
        var fg = 0.2126 * Blend(text.R, background.R) + 0.7152 * Blend(text.G, background.G)
            + 0.0722 * Blend(text.B, background.B);
        var bg = 0.2126 * Linear(background.R) + 0.7152 * Linear(background.G) + 0.0722 * Linear(background.B);
        var contrast = (Math.Max(fg, bg) + 0.05) / (Math.Min(fg, bg) + 0.05);
        Assert.True(contrast >= 4.5, $"Text {text} over {background} has contrast {contrast:F2} to 1.");
    }
}
