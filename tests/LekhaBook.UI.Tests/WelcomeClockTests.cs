using Bunit;
using LekhaBook.UI.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace LekhaBook.UI.Tests;

/// <summary>Verifies the animated Welcome: Lekha Book Nepal banner displays formatted BS &amp; AD dates and live clock.</summary>
public sealed class WelcomeClockTests : TestContext
{
    public WelcomeClockTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddMudServices();
    }

    [Fact]
    public void Welcome_banner_shows_welcome_nepal_text_dual_bs_ad_dates_and_formatted_time()
    {
        var fixedTime = new DateTimeOffset(2026, 12, 1, 22, 15, 42, TimeSpan.FromMinutes(345));

        var cut = RenderComponent<WelcomeClockBanner>(p => p
            .Add(x => x.FixedNow, fixedTime));

        Assert.Contains("Welcome: Lekha Book Nepal", cut.Markup);
        Assert.Contains("01 Dec 2026 AD", cut.Markup);
        Assert.Contains("BS", cut.Markup);
        Assert.Contains("10", cut.Markup);
        Assert.Contains("15", cut.Markup);
        Assert.Contains("42", cut.Markup);
        Assert.Contains("PM", cut.Markup);
        Assert.Contains("Tue", cut.Markup);
    }
}
