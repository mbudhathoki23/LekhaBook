using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Pages.Account;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

/// <summary>The first setup is online; only books started earlier without an account open without one (D65).</summary>
public sealed class FirstSetupTests : ComponentTestContext
{
    private void Use(FakeSession session, ManualSync? sync = null)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<ISessionService>(session);
        Services.AddSingleton<IDeviceUnlock, UnsupportedDeviceUnlock>();
        Services.AddSingleton<IConnectivityService>(sync ?? new ManualSync(SyncState.Synced));
        Renderer.SetRendererInfo(new RendererInfo("Test", isInteractive: true));
    }

    [Fact]
    public void A_new_device_offers_no_way_to_start_books_without_an_account()
    {
        Use(new FakeSession());
        var page = Render<SignIn>();

        Assert.DoesNotContain("offline", page.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("signup", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Offline_books_already_on_the_device_can_still_be_opened()
    {
        var session = new FakeSession { HasLocalBooks = true };
        Use(session);
        var page = Render<SignIn>();

        await page.FindAll("button").Single(b => b.TextContent.Contains("Open the offline books", StringComparison.Ordinal)).ClickAsync(new());

        Assert.True(session.OpenedLocalBooks);
        Assert.EndsWith("/dashboard", Services.GetRequiredService<NavigationManager>().Uri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SyncState.Offline, 1)]
    [InlineData(SyncState.Synced, 0)]
    public async Task Setup_says_it_needs_internet_only_without_a_connection(SyncState state, int notices)
    {
        var sync = new ManualSync(state);
        await sync.SyncNowAsync();
        Use(new FakeSession(), sync);

        var notice = Render<OfflineNotice>(p => p.Add(c => c.Text, "Offline.SetupNeedsInternet").Add(c => c.Wait, TimeSpan.Zero));

        notice.WaitForAssertion(() => Assert.Equal(notices, notice.FindAll("[data-offline-notice]").Count));
    }
}
