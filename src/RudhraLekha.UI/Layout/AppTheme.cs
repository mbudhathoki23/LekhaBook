using MudBlazor;

namespace RudhraLekha.UI.Layout;

/// <summary>
/// RudhraLekha colours and type. Our own palette, not the reference app's: the navy of the logo's wordmark is the
/// ledger's cover (menu and phone app bar), indigo is for actions, teal for the tick. Sizes and shapes are in
/// wwwroot/theme.css.
/// </summary>
public static class AppTheme
{
    private const string Cover = "#1C2460";
    private const string Ink = "#171C33";
    private const string Paper = "#FFFFFF";

    // Mukta ships with the app (wwwroot/theme.css) for Latin and Devanagari. The rest are each platform's own, for
    // other scripts: Android, Windows, then Apple and the rest.
    private static readonly string[] Fonts =
        ["Mukta", "Roboto", "Segoe UI Variable Text", "Segoe UI", "system-ui", "Nirmala UI", "Noto Sans Devanagari", "sans-serif"];

    public static MudTheme Theme { get; } = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#3949AB",
            Secondary = "#00766B",
            TextPrimary = Ink,
            TextSecondary = "#565D75",
            Success = "#187446",
            Error = "#B3261E",
            Info = "#0865B3",
            Warning = "#985000",
            AppbarBackground = Cover,
            AppbarText = Paper,
            DrawerBackground = Cover,
            DrawerText = "#D3D8F2",
            DrawerIcon = "#AAB4E4",
            Background = "#F0F3F9",
            Surface = Paper,
            LinesDefault = "#DCE2EE",
            LinesInputs = "#868EA8",
            TableLines = "#DCE2EE",
            Divider = "#DCE2EE",
        },
        PaletteDark = new PaletteDark
        {
            // These colors serve as both text on a dark surface and backgrounds for filled controls.
            TextPrimary = "#ECEEF8",
            TextSecondary = "#B3B9D3",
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
            AppbarBackground = "#232B63",
            AppbarText = Paper,
            DrawerBackground = "#171B3B",
            DrawerText = "#D3D8F2",
            DrawerIcon = "#AAB4E4",
            Background = "#0F1226",
            BackgroundGray = "#232845",
            Surface = "#191D36",
            LinesDefault = "#2F3557",
            LinesInputs = "#757DA3",
            TableLines = "#2F3557",
            Divider = "#2F3557",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = Fonts, LetterSpacing = "normal" },
            Button = new ButtonTypography { FontWeight = "600", LetterSpacing = "normal", TextTransform = "none" },
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "8px",
        },
    };
}
