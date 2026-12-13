using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RudhraLekha.Api.Security;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

/// <summary>
/// Server-side subscription billing for Online Cloud Mode (eSewa ePay v2, Khalti KPG-2, Stripe Checkout + Webhooks,
/// and Google Play Billing). Every online user automatically receives a 14-day Free Cloud Trial.
/// An order is activated only by <see cref="BillingPayments"/>: after the gateway confirms it, and once.
/// </summary>
public static partial class BillingEndpoints
{
    public const string GatewayHttpClient = "billing-gateways";

    public const string RateLimitPolicy = "billing";

    public static void MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/billing").RequireAuthorization();
        api.MapGet("/status", GetStatus);
        api.MapPost("/checkout", StartCheckout).RequireRateLimiting(RateLimitPolicy);
        api.MapPost("/verify", VerifyPayment).RequireRateLimiting(RateLimitPolicy);
        api.MapPost("/payments/{paymentId:guid}/check", CheckPayment).RequireRateLimiting(RateLimitPolicy);

        // Unauthenticated webhook verified strictly by Stripe's HMAC-SHA256 Stripe-Signature header.
        app.MapPost("/api/billing/webhooks/stripe", HandleStripeWebhook).AllowAnonymous();
    }

    // ---------------- Helpers used across CompanyEndpoints for limit enforcement ----------------

    public static bool IsEnforcementEnabled(IConfiguration config) =>
        config.GetValue("Billing:EnforceLimits", false);

    public static async Task<Subscription> GetOrCreateSubscriptionAsync(PostgresDbContext db, Guid userId, TimeProvider clock)
    {
        var existing = await db.Subscriptions.SingleOrDefaultAsync(s => s.UserId == userId);
        if (existing is not null)
        {
            return existing;
        }

        var trial = BillingCatalog.CreateTrial(userId, clock.GetUtcNow().UtcDateTime);
        db.Subscriptions.Add(trial);
        try
        {
            await db.SaveChangesAsync();
            return trial;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another request of this user's created it a moment ago.
            db.Entry(trial).State = EntityState.Detached;
            return await db.Subscriptions.SingleAsync(s => s.UserId == userId);
        }
    }

    /// <summary>
    /// Reads a user's plan and locks it until the caller's transaction ends, so two requests cannot both take the
    /// last place under a limit. The subscription must exist already (<see cref="GetOrCreateSubscriptionAsync"/>
    /// before the transaction: a failed insert inside one would spoil it).
    /// </summary>
    public static Task<Subscription> LockSubscriptionAsync(PostgresDbContext db, Guid userId, DateTime nowUtc) =>
        BillingPayments.LockSubscriptionAsync(db, userId, nowUtc);

    /// <summary>
    /// Why the user may not own one more business, or null. Call inside the transaction that adds it, after
    /// <see cref="GetOrCreateSubscriptionAsync"/>.
    /// </summary>
    public static async Task<string?> CheckOneMoreCompanyAsync(PostgresDbContext db, Guid userId, DateTime nowUtc)
    {
        var plan = await LockSubscriptionAsync(db, userId, nowUtc);
        var owned = await db.CompanyMembers.CountAsync(
            m => m.UserId == userId && m.Role == CompanyRole.Owner && m.Status == MemberStatus.Active);
        return BillingCatalog.CheckCreateCompany(plan, owned, nowUtc);
    }

    public static ProblemHttpResult PaymentRequired(string detail) =>
        TypedResults.Problem(
            title: "Subscription required",
            detail: detail,
            statusCode: StatusCodes.Status402PaymentRequired);

    public static bool AnyGatewayEnabled(IConfiguration config) =>
        ReadESewa(config).Enabled || ReadKhalti(config).Enabled || ReadStripe(config).Enabled;

    // ---------------- GET /api/billing/status ----------------

    private static async Task<Results<Ok<BillingStatusResponse>, UnauthorizedHttpResult>> GetStatus(
        HttpContext http, PostgresDbContext db, IConfiguration config, IHostEnvironment env, TimeProvider clock)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId)
        {
            return TypedResults.Unauthorized();
        }

        var sub = await GetOrCreateSubscriptionAsync(db, userId, clock);
        return TypedResults.Ok(await BuildStatusAsync(db, sub, config, env, clock));
    }

    private static async Task<BillingStatusResponse> BuildStatusAsync(
        PostgresDbContext db, Subscription sub, IConfiguration config, IHostEnvironment env, TimeProvider clock)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var spec = BillingCatalog.SpecFor(sub.Plan);
        var history = await db.PaymentTransactions.AsNoTracking()
            .Where(p => p.UserId == sub.UserId)
            .OrderByDescending(p => p.CreatedAtUtc)
            .Take(25)
            .ToListAsync();

        var providers = new BillingProviderAvailabilityDto(
            ESewa: ReadESewa(config).Enabled,
            Khalti: ReadKhalti(config).Enabled,
            Stripe: ReadStripe(config).Enabled,
            GooglePlay: config.GetValue("Billing:GooglePlay:Enabled", false),
            SandboxTestMode: IsSandboxTestModeEnabled(config, env));

        // Only worth saying while the owner's businesses still have staff the plan no longer covers.
        var enforce = IsEnforcementEnabled(config);
        DateTime? staffReadOnlyFrom = enforce && sub.StaffEndedAtUtc is { } staffEnded
            && await db.CompanyMembers.AnyAsync(m => m.Role != CompanyRole.Owner && m.Status == MemberStatus.Active
                && db.CompanyMembers.Any(o => o.CompanyId == m.CompanyId && o.UserId == sub.UserId
                    && o.Role == CompanyRole.Owner && o.Status == MemberStatus.Active))
            ? staffEnded.AddDays(BillingCatalog.GraceDays)
            : null;

        return new BillingStatusResponse(
            Plan: sub.Plan.ToString(),
            PlanName: spec.Name,
            Status: BillingCatalog.EffectiveStatus(sub, now).ToString(),
            IsActive: BillingCatalog.IsActive(sub, now),
            DaysRemaining: BillingCatalog.DaysRemaining(sub, now),
            CurrentPeriodEndUtc: sub.CurrentPeriodEndUtc,
            MaxCompanies: spec.MaxCompanies,
            MaxStaffPerCompany: spec.MaxStaffPerCompany,
            IncludesStaff: spec.IncludesStaff,
            EnforcementEnabled: enforce,
            Providers: providers,
            Plans: BillingCatalog.PaidPlans.Select(p => new BillingPlanDto(
                p.Code, p.Name, p.BillingCycle, p.PriceNpr, p.PriceUsd, p.DurationDays,
                p.MaxCompanies, p.MaxStaffPerCompany, p.IncludesStaff, p.IncludesPublicShareLinks)).ToList(),
            History: history.Select(h => new PaymentRecordDto(
                h.Id, h.Plan.ToString(), h.Provider.ToString(), h.Status.ToString(),
                h.Amount, h.Currency, h.TransactionRef, h.ProviderRef, h.CreatedAtUtc, h.CompletedAtUtc)).ToList(),
            ReadOnlyFromUtc: enforce ? BillingCatalog.ReadOnlyFrom(sub, isOwner: true, now) : null,
            StaffReadOnlyFromUtc: staffReadOnlyFrom);
    }

    private static bool IsSandboxTestModeEnabled(IConfiguration config, IHostEnvironment env) =>
        config.GetValue("Billing:AllowSandboxTestMode", env.IsDevelopment());

    internal sealed record ESewaConfig(bool Enabled, string ProductCode, string SecretKey, string FormUrl, string StatusUrl);

    internal static ESewaConfig ReadESewa(IConfiguration config)
    {
        var productCode = config["Billing:ESewa:ProductCode"] ?? string.Empty;
        var secretKey = config["Billing:ESewa:SecretKey"] ?? string.Empty;
        var enabled = config.GetValue("Billing:ESewa:Enabled", false)
            && !string.IsNullOrWhiteSpace(productCode) && !string.IsNullOrWhiteSpace(secretKey);
        var sandbox = config.GetValue("Billing:ESewa:UseSandbox", false); // test mode is asked for, never assumed
        var formUrl = sandbox
            ? "https://rc-epay.esewa.com.np/api/epay/main/v2/form"
            : "https://epay.esewa.com.np/api/epay/main/v2/form";
        var statusUrl = sandbox
            ? "https://rc.esewa.com.np/api/epay/transaction/status/"
            : "https://esewa.com.np/api/epay/transaction/status/";
        return new(enabled, productCode, secretKey, formUrl, statusUrl);
    }

    internal sealed record KhaltiConfig(bool Enabled, string SecretKey, string BaseUrl);

    internal static KhaltiConfig ReadKhalti(IConfiguration config)
    {
        var secretKey = config["Billing:Khalti:SecretKey"] ?? string.Empty;
        var enabled = config.GetValue("Billing:Khalti:Enabled", false) && !string.IsNullOrWhiteSpace(secretKey);
        var sandbox = config.GetValue("Billing:Khalti:UseSandbox", false);
        var baseUrl = sandbox ? "https://dev.khalti.com/api/v2" : "https://khalti.com/api/v2";
        return new(enabled, secretKey, baseUrl);
    }

    internal sealed record StripeConfig(bool Enabled, string SecretKey, string WebhookSecret);

    internal static StripeConfig ReadStripe(IConfiguration config)
    {
        var secretKey = config["Billing:Stripe:SecretKey"] ?? string.Empty;
        var webhookSecret = config["Billing:Stripe:WebhookSecret"] ?? string.Empty;
        var enabled = config.GetValue("Billing:Stripe:Enabled", false) && !string.IsNullOrWhiteSpace(secretKey);
        return new(enabled, secretKey, webhookSecret);
    }

    private static ValidationProblem Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
}
