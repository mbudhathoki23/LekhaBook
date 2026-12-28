using Bunit;
using RudhraLekha.Contracts;
using RudhraLekha.UI;
using RudhraLekha.UI.Pages.Account;
using RudhraLekha.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace RudhraLekha.UI.Tests;

public sealed class AccountSecurityTests : ComponentTestContext
{
    private readonly Session _session = new();
    private readonly SecurityApi _security = new();

    public AccountSecurityTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddRudhraLekhaUI();
        Services.AddSingleton<ISessionService>(_session);
        Services.AddSingleton<IDeviceUnlock, UnsupportedDeviceUnlock>();
        Services.AddSingleton<IConnectivityService>(new ManualSync(SyncState.Synced));
        Services.AddSingleton<IAccountSecurity>(_security);
        Renderer.SetRendererInfo(new RendererInfo("Test", isInteractive: true));
    }

    [Fact]
    public void Password_sign_in_shows_a_separate_code_step_and_supports_recovery_codes()
    {
        var page = Render<SignIn>();
        page.Find("input[autocomplete=username]").Input("user@example.test");
        page.Find("input[type=password]").Input("test-password");
        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Contains("Verify your sign-in", page.Markup));
        Assert.Empty(page.FindAll("input[type=password]"));
        page.FindAll("button").Single(b => b.TextContent.Contains("Use a recovery code", StringComparison.Ordinal)).Click();
        page.Find("input").Input("abcde-fghij");
        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Equal("abcde-fghij", _session.Recovery));
        Assert.Null(_session.Authenticator);
    }

    [Theory]
    [InlineData("+977 984-123-4567", true)]
    [InlineData("user@example.test", true)]
    [InlineData("not a login", false)]
    [InlineData("user@", false)]
    public void Sign_in_accepts_an_email_or_a_phone_number_and_rejects_anything_else(string name, bool accepted)
    {
        var page = Render<SignIn>();
        page.Find("input[autocomplete=username]").Input(name);
        page.Find("input[type=password]").Input("test-password");
        page.Find("form").Submit();

        if (accepted)
        {
            page.WaitForAssertion(() => Assert.Equal(name, _session.SignedInWith));
        }
        else
        {
            Assert.Null(_session.SignedInWith);
            Assert.Contains("Enter a valid email address or phone number.", page.Markup);
        }
    }

    [Fact]
    public void The_security_page_saves_the_sign_in_phone_number()
    {
        _session.IsSignedIn = true;
        var page = Render<Security>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("input[data-phone-field]")));
        var save = () => page.FindAll("button").Single(b => b.TextContent.Trim() == "Save");
        Assert.True(save().HasAttribute("disabled"));

        page.Find("input[data-phone-field]").Input("not a phone");
        Assert.Contains("Enter a valid phone number.", page.Markup);
        Assert.True(save().HasAttribute("disabled") || _security.PhoneSent is null);

        _session.SavedPhone = "9841234567";
        page.Find("input[data-phone-field]").Input("+977 984-123-4567");
        save().Click();
        page.WaitForAssertion(() => Assert.Equal("+977 984-123-4567", _security.PhoneSent));
        page.WaitForAssertion(() => Assert.Contains("Phone number saved.", page.Markup));
    }

    [Fact]
    public void Authenticator_setup_generates_a_local_qr_and_hides_codes_after_acknowledgement()
    {
        var page = Render<Security>();
        page.WaitForAssertion(() => Assert.Contains("Set up an authenticator app", page.Markup));
        Assert.Empty(page.FindAll("img"));
        page.FindAll("button").Single(b => b.TextContent.Contains("Set up an authenticator app", StringComparison.Ordinal)).Click();
        page.WaitForAssertion(() => Assert.StartsWith("data:image/png;base64,", page.Find("img").GetAttribute("src")));
        page.Find("input").Input("123456");
        page.FindAll("button").Single(b => b.TextContent.Contains("Verify and continue", StringComparison.Ordinal)).Click();
        page.WaitForAssertion(() => Assert.Contains("abcde-fghij", page.Markup));
        Assert.Empty(page.FindAll("img"));
        page.FindAll("button").Single(b => b.TextContent.Contains("I have saved these codes", StringComparison.Ordinal)).Click();
        Assert.DoesNotContain("abcde-fghij", page.Markup);
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", page.Markup);
    }

    private sealed class SecurityApi : IAccountSecurity
    {
        public string? PhoneSent { get; private set; }
        public Task<ApiResult<bool>> SetPhoneAsync(string phone) { PhoneSent = phone; return Task.FromResult(new ApiResult<bool>(true, null, 204)); }

        public Task<ApiResult<TwoFactorState>> GetTwoFactorAsync() => Task.FromResult(
            new ApiResult<TwoFactorState>(new(string.Empty, 0, null, false, false), null, 200));

        public Task<ApiResult<TwoFactorState>> ConfigureTwoFactorAsync(TwoFactorChange change) => Task.FromResult(
            new ApiResult<TwoFactorState>(new(change.Enable == true ? "" : "JBSWY3DPEHPK3PXP", change.Enable == true ? 1 : 0,
                change.Enable == true ? ["abcde-fghij"] : null, change.Enable == true, false), null, 200));
    }

    private sealed class Session : ISessionService
    {
        public bool IsInitialized => true;
        public bool IsSignedIn { get; set; }
        public bool IsOffline => false;
        public MeResponse? Me { get; private set; } = new(Guid.CreateVersion7(), "user@example.test", "Test", []);
        public CompanySummary? CurrentCompany => null;
        public string? UserName => "Test";
        public string? CompanyName => null;
        public string? Recovery { get; private set; }
        public string? Authenticator { get; private set; }
        public string? SignedInWith { get; private set; }
        public event EventHandler? Changed { add { } remove { } }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task<SignInOutcome> SignInAsync(string email, string password, string? returnUrl, string? twoFactorCode = null, string? recoveryCode = null)
        {
            SignedInWith = email;
            Authenticator = twoFactorCode;
            Recovery = recoveryCode;
            return Task.FromResult(twoFactorCode is null && recoveryCode is null ? new SignInOutcome(null, RequiresTwoFactor: true) : new SignInOutcome(null));
        }
        public Task<SignInOutcome> RegisterAsync(string displayName, string email, string password, string? returnUrl, string? phone = null) => throw new NotSupportedException();
        public Task SignOutAsync() => Task.CompletedTask;
        public Task SelectCompanyAsync(Guid companyId) => Task.CompletedTask;
        public Task RefreshAsync() { Me = Me! with { Phone = SavedPhone }; return Task.CompletedTask; }
        public string? SavedPhone { get; set; }
        public bool Can(string permission) => false;
    }
}
