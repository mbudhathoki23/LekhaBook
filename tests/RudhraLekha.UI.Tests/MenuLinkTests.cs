using System.Reflection;
using System.Text.RegularExpressions;
using Bunit;
using RudhraLekha.UI.Layout;
using RudhraLekha.UI.Pages;
using RudhraLekha.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace RudhraLekha.UI.Tests;

/// <summary>Every menu entry opens a screen, and "back to dashboard" really is a link.</summary>
public sealed partial class MenuLinkTests : TestContext
{
    public MenuLinkTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddMudServices();
    }

    [Fact]
    public void Back_to_dashboard_on_a_missing_screen_is_a_link()
    {
        var cut = RenderComponent<NotFound>();

        // With an empty address MudButton renders a button that does nothing when pressed.
        Assert.Equal("/dashboard", cut.Find("a.mud-button-root").GetAttribute("href"));
    }

    [Theory]
    [InlineData("Layout/NavMenu.razor")]
    [InlineData("Layout/BottomNav.razor")]
    [InlineData("Pages/Settings.razor")]
    public void Every_menu_address_has_a_screen(string menu)
    {
        var routes = typeof(NotFound).Assembly.GetTypes()
            .SelectMany(t => t.GetCustomAttributes<RouteAttribute>())
            .Select(r => r.Template.Trim('/'))
            .ToHashSet();
        var webProgram = File.ReadAllText(Path.Combine(UiFolder(), "..", "RudhraLekha.Web", "Program.cs"));
        routes.UnionWith(DownloadEndpoint().Matches(webProgram).Select(m => m.Groups[1].Value.Trim('/')));

        var addresses = Href().Matches(File.ReadAllText(Path.Combine(UiFolder(), menu))).Select(m => m.Groups[1].Value.Trim('/')).ToList();

        Assert.NotEmpty(addresses);
        Assert.All(addresses, address => Assert.Contains(address, routes));
    }

    [Theory]
    [InlineData("Web", "true")]
    [InlineData("Windows", null)]
    [InlineData("Android", null)]
    public void Menu_nav_enables_open_in_new_tab_context_menu_only_on_web(string platform, string? expected)
    {
        Services.AddSingleton<IPlatformInfo>(new StubPlatformInfo(platform));

        var nav = RenderComponent<NavMenu>();
        var bottom = RenderComponent<BottomNav>();

        Assert.Equal(expected, nav.Find("[data-open-new-tab-label]").GetAttribute("data-nav-context-menu"));
        Assert.Equal("Open in new tab", nav.Find("[data-open-new-tab-label]").GetAttribute("data-open-new-tab-label"));
        Assert.Equal(expected, bottom.Find("nav.bottom-nav").GetAttribute("data-nav-context-menu"));
        Assert.Equal("Open in new tab", bottom.Find("nav.bottom-nav").GetAttribute("data-open-new-tab-label"));
    }

    private sealed class StubPlatformInfo(string platform) : IPlatformInfo
    {
        public string Platform => platform;
        public string FormFactor => platform == "Web" ? "Web" : "Desktop";
    }

    private static string UiFolder([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "RudhraLekha.UI");

    [GeneratedRegex("""(?:Href|href)="([a-z/-]*)"(?=[\s/>])""")]
    private static partial Regex Href();

    [GeneratedRegex("""\.MapMethods\("(/download/[a-z-]+)"\s*,""")]
    private static partial Regex DownloadEndpoint();
}
