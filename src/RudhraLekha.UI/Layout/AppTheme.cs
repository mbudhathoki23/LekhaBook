using MudBlazor;

namespace RudhraLekha.UI.Layout;

/// <summary>RudhraLekha colours and type. Our own palette, not the reference app's.</summary>
public static class AppTheme
{
    private const string Ink = "#191D29";

    // No font files ship with the app, so name each platform's own: Android, Windows, then Apple and the rest.
    private static readonly string[] Fonts = ["Roboto", "Segoe UI", "system-ui", "Nirmala UI", "Noto Sans Devanagari", "sans-serif"];

    public static MudTheme Theme { get; } = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#3949AB",
            Secondary = "#00766B",
            TextSecondary = "#616575",
            Success = "#187446",
            Error = "#B3261E",
            Info = "#0865B3",
            Warning = "#985000",
            AppbarBackground = "#3949AB",
            Background = "#F5F6FA",
        },
        PaletteDark = new PaletteDark
        {
            // These colors serve as both text on a dark surface and backgrounds for filled controls.
            TextSecondary = "#B8BBC8",
            DrawerText = "#D1D3DF",
            Primary = "#A6B3FF",
            Secondary = "#4DB6AC",
            Success = "#4BD597",
            Error = "#FF929A",
            Info = "#76C3FF",
            Warning = "#FFBA63",
            PrimaryContrastText = Ink,
            SecondaryContrastText = Ink,
            SuccessContrastText = Ink,
            ErrorContrastText = Ink,
            InfoContrastText = Ink,
            WarningContrastText = Ink,
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = Fonts },
            Button = new ButtonTypography { FontWeight = "600", LetterSpacing = "normal", TextTransform = "none" },
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "8px",
        },
    };
}
