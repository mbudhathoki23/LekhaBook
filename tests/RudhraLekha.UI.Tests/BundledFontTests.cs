using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using RudhraLekha.UI.Layout;

namespace RudhraLekha.UI.Tests;

/// <summary>A font that fails to load shows no error, only the device's own font (D62).</summary>
public sealed partial class BundledFontTests
{
    [Fact]
    public void Every_font_file_the_stylesheet_names_ships_with_its_licence()
    {
        var root = Path.Combine(UiFolder(), "wwwroot");
        var files = FontUrl().Matches(File.ReadAllText(Path.Combine(root, "theme.css"))).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(6, files.Count);
        Assert.All(files, file => Assert.True(File.Exists(Path.Combine(root, file)), file));
        Assert.Contains("SIL OPEN FONT LICENSE", File.ReadAllText(Path.Combine(root, "fonts", "OFL.txt")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_theme_asks_for_the_bundled_font_first() =>
        Assert.Equal("Mukta", AppTheme.Theme.Typography.Default.FontFamily![0]);

    private static string UiFolder([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "RudhraLekha.UI");

    [GeneratedRegex("""url\("(fonts/[^"]+)"\)""")]
    private static partial Regex FontUrl();
}
