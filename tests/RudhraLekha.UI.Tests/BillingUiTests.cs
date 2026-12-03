using System.Globalization;
using Bunit;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Pages;
using RudhraLekha.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace RudhraLekha.UI.Tests;

/// <summary>Verifies Billing UI rendering, BS dates, Arabic RTL currency isolation, non-owner guard, and callback verification.</summary>
public sealed class BillingUiTests : TestContext
{
    public BillingUiTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddMudServices();
    }

    [Fact]
    public void Billing_page_shows_upgrade_card_in_offline_local_mode()
    {
        Services.AddSingleton<ISessionService>(new FakeSession(isLocalMode: true));
        Services.AddSingleton<IBillingApi>(new FakeBillingApi(SampleStatus()));

        var cut = RenderComponent<Billing>();

        Assert.Contains("Offline Local Mode is free forever", cut.Markup);
        Assert.Contains("href=\"upgrade\"", cut.Markup);
    }

    [Theory]
    [InlineData("ne", "१४-दिने क्लाउड परीक्षण", "परीक्षण", "प्रतीक्षारत")]
    [InlineData("ar", "تجربة سحابية لمدة 14 يوماً", "تجريبي", "قيد الانتظار")]
    [InlineData("bn", "১৪ দিনের ক্লাউড ট্রায়াল", "ট্রায়াল", "অপেক্ষমাণ")]
    [InlineData("zh", "14 天云端试用", "试用中", "待确认")]
    [InlineData("ja", "14日間クラウドトライアル", "トライアル中", "処理中")]
    public void Billing_page_localizes_plan_status_and_history_in_every_language_without_leaking_raw_enums(
        string languageCode, string expectedPlan, string expectedStatus, string expectedPaymentStatus)
    {
        var previous = CultureInfo.CurrentUICulture;
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            var culture = Languages.CultureFor(languageCode);
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;

            Services.AddSingleton<ISessionService>(new FakeSession(isLocalMode: false, calendar: "BS"));
            Services.AddSingleton<IBillingApi>(new FakeBillingApi(SampleStatus()));

            var cut = RenderComponent<Billing>();

            Assert.Contains(expectedPlan, cut.Markup);
            Assert.Contains(expectedStatus, cut.Markup);
            Assert.Contains(expectedPaymentStatus, cut.Markup);
            Assert.Contains("LB-20261201-TEST", cut.Markup);
            // Raw internal enum identifiers must not leak into translated UI.
            Assert.DoesNotContain(">Trialing<", cut.Markup);
            Assert.DoesNotContain(">ProYearly<", cut.Markup);
            Assert.DoesNotContain(">Pending<", cut.Markup);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void Billing_prices_isolate_currency_order_in_arabic_rtl_and_use_lakh_grouping_for_npr()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = Languages.CultureFor("en");
            Assert.Equal("Rs. 2,499", BillingLabels.FormatPlanPrice(2499m, "NPR"));
            Assert.Equal("Rs. 1,05,000", BillingLabels.FormatPlanPrice(105000m, "NPR"));
            Assert.Equal("$39", BillingLabels.FormatPlanPrice(39.00m, "USD"));
            Assert.Equal("$4.99", BillingLabels.FormatPlanPrice(4.99m, "USD"));
            Assert.Equal("Rs. 2,499.00", BillingLabels.FormatPaymentAmount(2499m, "NPR"));
            Assert.Equal("USD 39.00", BillingLabels.FormatPaymentAmount(39m, "USD"));

            CultureInfo.CurrentUICulture = Languages.CultureFor("ar");
            Assert.Equal("\u2066Rs. 2,499\u2069", BillingLabels.FormatPlanPrice(2499m, "NPR"));
            Assert.Equal("\u2066$39\u2069", BillingLabels.FormatPlanPrice(39m, "USD"));
            Assert.Equal("\u2066Rs. 2,499.00\u2069", BillingLabels.FormatPaymentAmount(2499m, "NPR"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void Billing_page_blocks_non_owner_checkout_until_own_business_checkbox_is_ticked()
    {
        Services.AddSingleton<ISessionService>(new FakeSession(isLocalMode: false, role: "Accountant"));
        Services.AddSingleton<IBillingApi>(new FakeBillingApi(SampleStatus()));

        var cut = RenderComponent<Billing>();

        Assert.Contains("belongs to its owner", cut.Markup);
        var subscribeButtons = cut.FindAll("button").Where(b => b.TextContent.Contains("Subscribe")).ToList();
        Assert.NotEmpty(subscribeButtons);
        Assert.All(subscribeButtons, b => Assert.True(b.HasAttribute("disabled")));
    }

    [Fact]
    public void Billing_callback_verifies_gateway_return_and_handles_cancellation()
    {
        var api = new FakeBillingApi(SampleStatus());
        var session = new FakeSession(isLocalMode: false);
        Services.AddSingleton<ISessionService>(session);
        Services.AddSingleton<IBillingApi>(api);
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        nav.NavigateTo("http://localhost/billing/callback/ESewa?failed=1");
        var cancelled = RenderComponent<BillingCallback>(p => p.Add(x => x.Gateway, "ESewa"));
        Assert.Contains("Payment was cancelled", cancelled.Markup);
        Assert.Null(api.LastVerified);

        nav.NavigateTo("http://localhost/billing/callback/ESewa?data=eyJzdGF0dXMiOiJDT01QTEVURSJ9");
        var verified = RenderComponent<BillingCallback>(p => p.Add(x => x.Gateway, "ESewa"));
        Assert.Contains("Subscription activated!", verified.Markup);
        Assert.Equal("ESewa", api.LastVerified?.Provider);
        Assert.Equal("eyJzdGF0dXMiOiJDT01QTEVURSJ9", api.LastVerified?.ESewaData);
        Assert.Equal(1, session.RefreshCalls);
    }

    private static BillingStatusResponse SampleStatus() => new(
        Plan: "Trial",
        PlanName: "14-Day Cloud Trial",
        Status: "Trialing",
        IsActive: true,
        DaysRemaining: 12,
        CurrentPeriodEndUtc: new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc),
        MaxCompanies: 3,
        MaxStaffPerCompany: 3,
        IncludesStaff: true,
        EnforcementEnabled: true,
        Providers: new BillingProviderAvailabilityDto(ESewa: true, Khalti: true, Stripe: true, GooglePlay: false, SandboxTestMode: true),
        Plans:
        [
            new("ProYearly", "Pro Cloud", "Yearly", 2499m, 39m, 365, 3, 1, false, true),
            new("BusinessYearly", "Business Team", "Yearly", 5999m, 99m, 365, 100, 10, true, true),
        ],
        History:
        [
            new(Guid.CreateVersion7(), "ProYearly", "ESewa", "Pending", 2499m, "NPR", "LB-20261201-TEST", null, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), null),
        ]);

    private sealed class FakeSession(bool isLocalMode, string role = "Owner", string calendar = "BS") : ISessionService
    {
        public int RefreshCalls { get; private set; }
        public bool IsInitialized => true;
        public bool IsSignedIn => true;
        public bool IsOffline => false;
        public bool IsLocalMode => isLocalMode;
        public MeResponse? Me => new(Guid.CreateVersion7(), "owner@example.test", "Owner", [CurrentCompany!]);
        public CompanySummary? CurrentCompany => new(Guid.CreateVersion7(), "Himalaya Traders", role, [], calendar);
        public string? UserName => "Owner";
        public string? CompanyName => "Himalaya Traders";
        public event EventHandler? Changed { add { } remove { } }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task<SignInOutcome> SignInAsync(string email, string password, string? returnUrl, string? twoFactorCode = null, string? recoveryCode = null) => throw new NotSupportedException();
        public Task<SignInOutcome> RegisterAsync(string displayName, string email, string password, string? returnUrl, string? phone = null) => throw new NotSupportedException();
        public Task SignOutAsync() => Task.CompletedTask;
        public Task SelectCompanyAsync(Guid companyId) => Task.CompletedTask;
        public Task RefreshAsync() { RefreshCalls++; return Task.CompletedTask; }
        public bool Can(string permission) => true;
    }

    private sealed class FakeBillingApi(BillingStatusResponse status) : IBillingApi
    {
        public VerifyPaymentRequest? LastVerified { get; private set; }

        public Task<ApiResult<BillingStatusResponse>> GetStatusAsync() =>
            Task.FromResult(new ApiResult<BillingStatusResponse>(status, null, 200));

        public Task<ApiResult<StartCheckoutResponse>> StartCheckoutAsync(StartCheckoutRequest request) =>
            Task.FromResult(new ApiResult<StartCheckoutResponse>(new StartCheckoutResponse(Guid.CreateVersion7(), "LB-TEST", request.Provider, CompletedImmediately: true), null, 200));

        public Task<ApiResult<VerifyPaymentResponse>> VerifyPaymentAsync(VerifyPaymentRequest request)
        {
            LastVerified = request;
            return Task.FromResult(new ApiResult<VerifyPaymentResponse>(new VerifyPaymentResponse(true, "Verified!", status), null, 200));
        }

        public Task<ApiResult<VerifyPaymentResponse>> CheckPaymentAsync(Guid paymentId) =>
            Task.FromResult(new ApiResult<VerifyPaymentResponse>(new VerifyPaymentResponse(true, "Verified!", status), null, 200));
    }
}
