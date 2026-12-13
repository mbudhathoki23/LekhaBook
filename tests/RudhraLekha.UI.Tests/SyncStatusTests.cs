using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MudBlazor;
using RudhraLekha.UI.Layout;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Pages;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class SyncStatusTests : TestContext
{
    [Theory]
    [InlineData(SyncState.Error, "Sync.Error")]
    [InlineData(SyncState.Pending, "Sync.Pending")]
    [InlineData(SyncState.Offline, "Sync.Offline")]
    [InlineData(SyncState.Synced, "Sync.OnlineSynced")]
    public async Task Manual_sync_and_the_status_chip_agree_on_the_outcome(SyncState outcome, string message)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var sync = new ManualSync(outcome);
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<ISessionService>(new FakeSession());
        Services.AddSingleton<ISyncService>(sync);
        Services.AddSingleton<IConnectivityService>(sync);
        var loc = Services.GetRequiredService<IStringLocalizer<SharedResource>>();
        var messages = RenderComponent<MudSnackbarProvider>();
        var chip = RenderComponent<SyncStatusChip>();
        var page = RenderComponent<SyncStatus>();

        await page.Find("button").ClickAsync(new());

        var expected = loc[message, sync.PendingCount].Value;
        messages.WaitForAssertion(() => Assert.Contains(expected, messages.Find(".mud-snackbar").TextContent));
        Assert.Equal(expected, chip.Find(".sync-label").TextContent);
        Assert.Equal(outcome == SyncState.Synced,
            page.FindAll(".mud-alert").Any(e => e.TextContent.Contains(loc["Sync.NoProblems"].Value, StringComparison.Ordinal)));
    }
}
