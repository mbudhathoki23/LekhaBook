using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using RudhraLekha.UI.Layout;
using RudhraLekha.UI.Pages.Account;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class SignUpTests : ComponentTestContext
{
    private readonly FakePreferences _preferences = new();

    public SignUpTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<ISessionService>(new FakeSession());
        Services.AddSingleton<IDeviceUnlock, UnsupportedDeviceUnlock>();
        Services.AddSingleton<ILanguageService>(_preferences);
        Services.AddSingleton<IConnectivityService>(new ManualSync(SyncState.Synced));
        Renderer.SetRendererInfo(new RendererInfo("Test", isInteractive: true));
    }

    [Fact]
    public void One_button_shows_and_hides_both_passwords()
    {
        var page = Render<SignUp>();
        string[] Types() => [.. page.FindAll("input[autocomplete=new-password]").Select(i => i.GetAttribute("type")!)];

        Assert.Equal(["password", "password"], Types());
        page.Find("button[aria-label='Show password']").Click();
        Assert.Equal(["text", "text"], Types());
        page.Find("button[aria-label='Hide password']").Click();
        Assert.Equal(["password", "password"], Types());
    }

    [Theory]
    [InlineData("", "", "", "name")]
    [InlineData("Asha", "asha", "abcdefg1", "email")]
    [InlineData("Asha", "asha@example.test", "abc", "new-password")]
    public async Task Submitting_moves_to_the_first_box_that_needs_attention(string name, string email, string password, string expected)
    {
        var page = Render<SignUp>();
        page.Find("input[autocomplete=name]").Input(name);
        page.Find("input[autocomplete=email]").Input(email);
        page.FindAll("input[autocomplete=new-password]")[0].Input(password);
        var before = Focused().Count;

        await page.Find("form").SubmitAsync();

        var box = page.FindComponents<MudTextField<string>>().First(f => f.Find("input").GetAttribute("autocomplete") == expected);
        Assert.Equal(before + 1, Focused().Count);
        Assert.Equal(box.Instance.InputReference!.ElementReference.Id, ((ElementReference)Focused()[^1].Arguments[0]!).Id);
    }

    /// <summary>The apps change language in place, which draws the page again. The web reloads instead.</summary>
    [Fact]
    public async Task Changing_the_language_in_an_app_redraws_the_page_and_its_cover()
    {
        RenderFragment body = builder =>
        {
            builder.OpenComponent<SignUp>(0);
            builder.CloseComponent();
        };
        var page = Render<AuthLayout>(p => p.Add(l => l.Body, body));
        Assert.Equal(3, page.FindAll(".auth-cover .signup-benefits li").Count);
        var form = page.FindComponent<SignUp>().Instance;

        await page.InvokeAsync(() => _preferences.SetDarkModeAsync(true)); // raises Changed, as a new language does

        page.WaitForAssertion(() => Assert.NotSame(form, page.FindComponent<SignUp>().Instance));
        Assert.Equal(3, page.FindAll(".auth-cover .signup-benefits li").Count);
    }

    [Fact]
    public void Each_password_rule_is_ticked_as_it_is_met()
    {
        var page = Render<SignUp>();
        page.FindAll("input[autocomplete=new-password]")[0].Input("abc1");
        Assert.Equal(["○ 8 characters", "✓ a number", "✓ a lowercase letter"],
            page.FindAll("#signup-password-rules li").Select(l => l.TextContent.Trim()));
    }

    private List<JSRuntimeInvocation> Focused() =>
        [.. JSInterop.Invocations.Where(i => i.Identifier.Contains("focus", StringComparison.OrdinalIgnoreCase) && i.Arguments.FirstOrDefault() is ElementReference)];
}
