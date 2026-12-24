using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.UI.Layout;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class MainLayoutTests : ComponentTestContext
{
    [Theory]
    [InlineData("transactions/new", "user", true)]
    [InlineData("transactions/new", "company", true)]
    [InlineData("transactions/new", "refresh", false)]
    [InlineData("transactions/new", "sync", false)]
    [InlineData("parties", "sync", true)]
    [InlineData("sales", "sync", true)]
    [InlineData("invoices/0199a000-0000-7000-8000-000000000001", "sync", true)]
    [InlineData("invoices/0199a000-0000-7000-8000-000000000001/edit", "sync", false)]
    [InlineData("dashboard", "sync", true)]
    [InlineData("settings", "sync", false)]
    [InlineData("upgrade", "user", false)]
    public async Task The_shell_replaces_stale_books_but_preserves_an_active_draft_and_upgrade_progress(
        string route, string change, bool replace)
    {
        var session = new FakeSession();
        var sync = new ManualSync(SyncState.Synced);
        Configure(session, sync);
        Services.GetRequiredService<NavigationManager>().NavigateTo(route);
        RenderFragment body = builder =>
        {
            builder.OpenComponent<Screen>(0);
            builder.CloseComponent();
        };
        var page = Render<MainLayout>(p => p.Add(c => c.Body, body));
        var first = page.FindComponent<Screen>().Instance;

        switch (change)
        {
            case "user": await page.InvokeAsync(session.SwitchUser); break;
            case "company": await page.InvokeAsync(() => session.SelectCompanyAsync(Guid.CreateVersion7())); break;
            case "refresh": await page.InvokeAsync(session.RefreshAsync); break;
            case "sync": await page.InvokeAsync(sync.Pull); break;
        }

        var current = page.FindComponent<Screen>().Instance;
        Assert.Equal(replace, !ReferenceEquals(first, current));
        Assert.Equal(replace, first.Disposed);
    }

    [Theory]
    [InlineData("Web", true)]
    [InlineData("Windows", true)]
    [InlineData("Web", false)]
    [InlineData("Windows", false)]
    public async Task The_shell_redirects_anonymous_visits_but_leaves_web_sign_out_to_the_cookie_endpoint(
        string platform, bool signedIn)
    {
        var session = new FakeSession();
        if (!signedIn) await session.SignOutAsync();
        Configure(session, new ManualSync(SyncState.Synced), platform);
        var navigation = Services.GetRequiredService<BunitNavigationManager>();
        navigation.NavigateTo("settings");
        var page = Render<MainLayout>();

        if (signedIn) await page.InvokeAsync(session.SignOutAsync);

        var route = navigation.ToBaseRelativePath(navigation.Uri);
        Assert.Equal(signedIn && platform == "Web" ? "settings" : "signin?returnUrl=settings", route);
        Assert.Equal(!signedIn && platform == "Web", navigation.History.First().Options.ForceLoad);
        Assert.Empty(page.FindAll(".mud-appbar"));
    }

    private void Configure(FakeSession session, ManualSync sync, string platform = "Windows")
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var preferences = new FakePreferences { Platform = platform };
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<ISessionService>(session);
        Services.AddSingleton<IPlatformInfo>(preferences);
        Services.AddSingleton<IThemeService>(preferences);
        Services.AddSingleton<ILanguageService>(preferences);
        Services.AddSingleton<ISyncService>(sync);
        Services.AddSingleton<IConnectivityService>(sync);
    }

    public sealed class Screen : ComponentBase, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
