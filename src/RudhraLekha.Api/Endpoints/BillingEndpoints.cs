using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using RudhraLekha.Api.Security;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace RudhraLekha.Api.Endpoints;

/// <summary>
/// Server-side subscription billing for Online Cloud Mode (eSewa ePay v2, Khalti KPG-2, Stripe Checkout + Webhooks,
/// and Google Play Billing). Every online user automatically receives a 14-day Free Cloud Trial.
/// An order is activated only by <see cref="BillingPayments"/>: after the gateway confirms it, and once.
/// </summary>
public static class BillingEndpoints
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
    public static async Task<Subscription> LockSubscriptionAsync(PostgresDbContext db, Guid userId, DateTime nowUtc)
    {
        await db.Subscriptions.Where(s => s.UserId == userId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdatedAtUtc, nowUtc));
        return await db.Subscriptions.AsNoTracking().SingleAsync(s => s.UserId == userId);
    }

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

    // ---------------- POST /api/billing/checkout ----------------

    private static async Task<Results<Ok<StartCheckoutResponse>, ValidationProblem, ProblemHttpResult, UnauthorizedHttpResult>> StartCheckout(
        StartCheckoutRequest request,
        HttpContext http,
        PostgresDbContext db,
        AuthDbContext auth,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IHostEnvironment env,
        TimeProvider clock)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        if (BillingCatalog.ParsePaidPlan(request.PlanCode) is not { } paidPlan)
        {
            return Invalid("planCode", "Choose a valid paid plan (ProMonthly, ProYearly, BusinessMonthly, BusinessYearly).");
        }

        if (BillingCatalog.ParseProvider(request.Provider) is not { } provider)
        {
            return Invalid("provider", "Choose a valid payment provider (ESewa, Khalti, Stripe, Manual).");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var spec = BillingCatalog.SpecFor(paidPlan);
        var sub = await GetOrCreateSubscriptionAsync(db, userId, clock);
        var txRef = $"LB-{now:yyyyMMdd}-{Guid.CreateVersion7():N}"[..32];
        var currency = provider == PaymentProvider.Stripe ? "USD" : "NPR";
        var amount = provider == PaymentProvider.Stripe ? spec.PriceUsd : spec.PriceNpr;

        var returnBase = ResolveReturnBaseUrl(request.ReturnBaseUrl, config);

        // Sandbox / Dev test activation (never allowed in Production unless explicitly enabled).
        if (provider == PaymentProvider.Manual)
        {
            if (!IsSandboxTestModeEnabled(config, env))
            {
                return TypedResults.Problem("Sandbox test checkout is disabled in production.", statusCode: StatusCodes.Status403Forbidden);
            }

            var payment = new PaymentTransaction
            {
                UserId = userId,
                SubscriptionId = sub.Id,
                Plan = paidPlan,
                Provider = PaymentProvider.Manual,
                Status = PaymentStatus.Completed,
                Amount = amount,
                Currency = currency,
                TransactionRef = txRef,
                ProviderRef = $"SANDBOX-{Guid.CreateVersion7():N}",
                CreatedAtUtc = now,
                CompletedAtUtc = now,
            };
            db.PaymentTransactions.Add(payment);
            BillingCatalog.ApplyPaidPlan(sub, paidPlan, PaymentProvider.Manual, now);
            await db.SaveChangesAsync();

            return TypedResults.Ok(new StartCheckoutResponse(payment.Id, payment.TransactionRef, provider.ToString(), CompletedImmediately: true));
        }

        if (provider == PaymentProvider.ESewa)
        {
            var esewa = ReadESewa(config);
            if (!esewa.Enabled)
            {
                return TypedResults.Problem("eSewa payments are not configured on this server yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var payment = CreatePendingPayment(userId, sub.Id, paidPlan, provider, amount, currency, txRef, now);
            db.PaymentTransactions.Add(payment);
            await db.SaveChangesAsync();

            var amtStr = PaymentSignatures.FormatESewaAmount(amount);
            var sig = PaymentSignatures.ESewaCheckoutSignature(amount, txRef, esewa.ProductCode, esewa.SecretKey);
            var fields = new Dictionary<string, string>
            {
                ["amount"] = amtStr,
                ["tax_amount"] = "0",
                ["total_amount"] = amtStr,
                ["transaction_uuid"] = txRef,
                ["product_code"] = esewa.ProductCode,
                ["product_service_charge"] = "0",
                ["product_delivery_charge"] = "0",
                ["success_url"] = $"{returnBase}/billing/callback/esewa", // no query: eSewa appends ?data= to it
                ["failure_url"] = $"{returnBase}/billing/callback/esewa?failed=1",
                ["signed_field_names"] = "total_amount,transaction_uuid,product_code",
                ["signature"] = sig,
            };

            return TypedResults.Ok(new StartCheckoutResponse(
                payment.Id, txRef, provider.ToString(),
                FormActionUrl: esewa.FormUrl,
                FormFields: fields));
        }

        if (provider == PaymentProvider.Khalti)
        {
            var khalti = ReadKhalti(config);
            if (!khalti.Enabled)
            {
                return TypedResults.Problem("Khalti payments are not configured on this server yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var payment = CreatePendingPayment(userId, sub.Id, paidPlan, provider, amount, currency, txRef, now);
            var client = httpFactory.CreateClient(GatewayHttpClient);
            using var msg = new HttpRequestMessage(HttpMethod.Post, $"{khalti.BaseUrl}/epayment/initiate/");
            msg.Headers.Authorization = new AuthenticationHeaderValue("Key", khalti.SecretKey);
            msg.Content = JsonContent.Create(new
            {
                return_url = $"{returnBase}/billing/callback/khalti",
                website_url = returnBase,
                amount = (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero),
                purchase_order_id = txRef,
                purchase_order_name = $"Rudhra Lekha {spec.Name} ({spec.BillingCycle})",
                customer_info = new { name = user.DisplayName ?? user.Email, email = user.Email },
            });

            using var resp = await client.SendAsync(msg);
            var raw = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                return TypedResults.Problem("Khalti could not start the payment session. Please try again.", statusCode: StatusCodes.Status502BadGateway);
            }

            using var doc = JsonDocument.Parse(raw);
            var pidx = doc.RootElement.TryGetProperty("pidx", out var pEl) ? pEl.GetString() : null;
            var paymentUrl = doc.RootElement.TryGetProperty("payment_url", out var uEl) ? uEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(pidx) || string.IsNullOrWhiteSpace(paymentUrl))
            {
                return TypedResults.Problem("Khalti returned an incomplete checkout response.", statusCode: StatusCodes.Status502BadGateway);
            }

            payment.ProviderRef = pidx;
            db.PaymentTransactions.Add(payment);
            await db.SaveChangesAsync();

            return TypedResults.Ok(new StartCheckoutResponse(payment.Id, txRef, provider.ToString(), RedirectUrl: paymentUrl));
        }

        if (provider == PaymentProvider.Stripe)
        {
            var stripe = ReadStripe(config);
            if (!stripe.Enabled)
            {
                return TypedResults.Problem("Stripe card payments are not configured on this server yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var payment = CreatePendingPayment(userId, sub.Id, paidPlan, provider, amount, currency, txRef, now);
            var client = httpFactory.CreateClient(GatewayHttpClient);
            using var msg = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/checkout/sessions");
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stripe.SecretKey);
            msg.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["mode"] = "payment",
                ["client_reference_id"] = txRef,
                ["customer_email"] = user.Email ?? string.Empty,
                ["success_url"] = $"{returnBase}/billing/callback/stripe?session_id={{CHECKOUT_SESSION_ID}}",
                ["cancel_url"] = $"{returnBase}/billing?cancelled=1",
                ["line_items[0][price_data][currency]"] = "usd",
                ["line_items[0][price_data][unit_amount]"] = ((long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture),
                ["line_items[0][price_data][product_data][name]"] = $"Rudhra Lekha — {spec.Name} ({spec.BillingCycle})",
                ["line_items[0][quantity]"] = "1",
            });

            using var resp = await client.SendAsync(msg);
            var raw = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                return TypedResults.Problem("Stripe could not start the checkout session. Please try again.", statusCode: StatusCodes.Status502BadGateway);
            }

            using var doc = JsonDocument.Parse(raw);
            var sessionId = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var url = doc.RootElement.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(url))
            {
                return TypedResults.Problem("Stripe returned an incomplete checkout response.", statusCode: StatusCodes.Status502BadGateway);
            }

            payment.ProviderRef = sessionId;
            db.PaymentTransactions.Add(payment);
            await db.SaveChangesAsync();

            return TypedResults.Ok(new StartCheckoutResponse(payment.Id, txRef, provider.ToString(), RedirectUrl: url));
        }

        return Invalid("provider", "Unsupported checkout provider.");
    }

    // ---------------- POST /api/billing/verify and /payments/{id}/check ----------------

    private static async Task<Results<Ok<VerifyPaymentResponse>, ValidationProblem, ProblemHttpResult, UnauthorizedHttpResult>> VerifyPayment(
        VerifyPaymentRequest request,
        HttpContext http,
        PostgresDbContext db,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IHostEnvironment env,
        TimeProvider clock,
        ILoggerFactory logs,
        CancellationToken ct)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId)
        {
            return TypedResults.Unauthorized();
        }

        var mine = db.PaymentTransactions.AsNoTracking().Where(p => p.UserId == userId);
        PaymentTransaction? payment;
        string? reference = null;
        switch (BillingCatalog.ParseProvider(request.Provider))
        {
            case PaymentProvider.ESewa:
                var esewa = ReadESewa(config);
                if (!esewa.Enabled || string.IsNullOrWhiteSpace(request.ESewaData))
                {
                    return Invalid("eSewaData", "Missing eSewa payment confirmation data.");
                }

                var decoded = PaymentSignatures.ParseAndVerifyESewaCallback(request.ESewaData, esewa.SecretKey);
                if (decoded is null || !decoded.SignatureValid)
                {
                    return TypedResults.Problem("eSewa payment signature verification failed.", statusCode: StatusCodes.Status400BadRequest);
                }

                if (!string.Equals(decoded.Status, "COMPLETE", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(decoded.ProductCode, esewa.ProductCode, StringComparison.Ordinal))
                {
                    return TypedResults.Problem($"eSewa payment was not completed (status: {decoded.Status}).", statusCode: StatusCodes.Status400BadRequest);
                }

                payment = await mine.SingleOrDefaultAsync(p => p.Provider == PaymentProvider.ESewa && p.TransactionRef == decoded.TransactionUuid, ct);
                if (payment is not null
                    && (!decimal.TryParse(decoded.TotalAmount.Replace(",", string.Empty), NumberStyles.Number, CultureInfo.InvariantCulture, out var paidAmount)
                        || paidAmount != payment.Amount))
                {
                    return TypedResults.Problem("Paid amount does not match the order total.", statusCode: StatusCodes.Status400BadRequest);
                }

                reference = decoded.TransactionCode;
                break;

            case PaymentProvider.Khalti:
                if (!ReadKhalti(config).Enabled || string.IsNullOrWhiteSpace(request.KhaltiPidx))
                {
                    return Invalid("khaltiPidx", "Missing Khalti payment token (pidx).");
                }

                payment = await mine.SingleOrDefaultAsync(p => p.Provider == PaymentProvider.Khalti && p.ProviderRef == request.KhaltiPidx, ct);
                break;

            case PaymentProvider.Stripe:
                if (!ReadStripe(config).Enabled || string.IsNullOrWhiteSpace(request.StripeSessionId))
                {
                    return Invalid("stripeSessionId", "Missing Stripe checkout session id.");
                }

                payment = await mine.SingleOrDefaultAsync(p => p.Provider == PaymentProvider.Stripe && p.ProviderRef == request.StripeSessionId, ct);
                break;

            default:
                return Invalid("provider", "This provider cannot be verified via callback.");
        }

        if (payment is null)
        {
            return TypedResults.Problem("Payment record not found.", statusCode: StatusCodes.Status404NotFound);
        }

        var (response, problem) = await ConfirmAsync(payment, reference, db, httpFactory, config, env, clock, logs, ct);
        return problem is null ? TypedResults.Ok(response!) : problem;
    }

    /// <summary>"Did my payment go through?" for an order whose return page was never reached.</summary>
    private static async Task<Results<Ok<VerifyPaymentResponse>, ProblemHttpResult, UnauthorizedHttpResult>> CheckPayment(
        Guid paymentId,
        HttpContext http,
        PostgresDbContext db,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IHostEnvironment env,
        TimeProvider clock,
        ILoggerFactory logs,
        CancellationToken ct)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId)
        {
            return TypedResults.Unauthorized();
        }

        if (await db.PaymentTransactions.AsNoTracking().SingleOrDefaultAsync(p => p.Id == paymentId && p.UserId == userId, ct) is not { } payment)
        {
            return TypedResults.Problem("Payment record not found.", statusCode: StatusCodes.Status404NotFound);
        }

        var (response, problem) = await ConfirmAsync(payment, reference: null, db, httpFactory, config, env, clock, logs, ct);
        return problem is null ? TypedResults.Ok(response!) : problem;
    }

    private static async Task<(VerifyPaymentResponse? Response, ProblemHttpResult? Problem)> ConfirmAsync(
        PaymentTransaction payment,
        string? reference,
        PostgresDbContext db,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IHostEnvironment env,
        TimeProvider clock,
        ILoggerFactory logs,
        CancellationToken ct)
    {
        var message = "Subscription is already active.";
        if (payment.Status == PaymentStatus.Pending)
        {
            var answer = await BillingPayments.AskAsync(payment, httpFactory, config, logs.CreateLogger(typeof(BillingPayments)), ct);
            if (answer.State == GatewayState.Unreachable)
            {
                return (null, TypedResults.Problem($"Could not confirm the payment with {payment.Provider}. Please try again in a few minutes.",
                    statusCode: StatusCodes.Status502BadGateway));
            }

            if (answer.State == GatewayState.NotPaid)
            {
                return (null, TypedResults.Problem($"{payment.Provider} has not confirmed this payment (status: {answer.Status ?? "unknown"}).",
                    statusCode: StatusCodes.Status400BadRequest));
            }

            // Not tied to the request: once the gateway has said yes, a closed connection must not lose it.
            if (await BillingPayments.CompleteAsync(db, payment.Id, reference ?? answer.Reference, clock.GetUtcNow().UtcDateTime, CancellationToken.None))
            {
                message = "Payment verified! Your subscription is now active.";
            }
        }
        else if (payment.Status != PaymentStatus.Completed)
        {
            return (null, TypedResults.Problem($"This payment is {payment.Status}.", statusCode: StatusCodes.Status400BadRequest));
        }

        var subscription = await db.Subscriptions.AsNoTracking().SingleAsync(s => s.Id == payment.SubscriptionId, ct);
        return (new VerifyPaymentResponse(true, message, await BuildStatusAsync(db, subscription, config, env, clock)), null);
    }

    // ---------------- POST /api/billing/webhooks/stripe ----------------

    private static async Task<IResult> HandleStripeWebhook(
        HttpRequest request, PostgresDbContext db, IConfiguration config, TimeProvider clock, ILoggerFactory logs)
    {
        var stripe = ReadStripe(config);
        if (string.IsNullOrWhiteSpace(stripe.WebhookSecret))
        {
            return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        using var reader = new StreamReader(request.Body);
        var payload = await reader.ReadToEndAsync();
        var sigHeader = request.Headers["Stripe-Signature"].ToString();
        var now = clock.GetUtcNow().UtcDateTime;

        if (!PaymentSignatures.VerifyStripeWebhookSignature(payload, sigHeader, stripe.WebhookSecret, now))
        {
            return TypedResults.BadRequest();
        }

        using var doc = JsonDocument.Parse(payload);
        var eventType = doc.RootElement.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
        // Delayed methods are unpaid when checkout completes and report success later.
        if (eventType is "checkout.session.completed" or "checkout.session.async_payment_succeeded"
            && doc.RootElement.TryGetProperty("data", out var data)
            && data.TryGetProperty("object", out var obj))
        {
            var payStatus = obj.TryGetProperty("payment_status", out var ps) ? ps.GetString() : null;
            var clientRef = obj.TryGetProperty("client_reference_id", out var cr) ? cr.GetString() : null;

            if (payStatus == "paid" && !string.IsNullOrWhiteSpace(clientRef))
            {
                var payment = await db.PaymentTransactions.AsNoTracking()
                    .SingleOrDefaultAsync(p => p.Provider == PaymentProvider.Stripe && p.TransactionRef == clientRef);
                if (payment is null)
                {
                    logs.CreateLogger(typeof(BillingPayments)).LogWarning(
                        "A paid Stripe event refers to an order this server does not have: {TransactionRef}.", clientRef);
                }
                else if (payment.Status == PaymentStatus.Pending)
                {
                    if (BillingPayments.IsPaidStripeSession(obj, payment))
                    {
                        await BillingPayments.CompleteAsync(db, payment.Id, reference: null, now);
                    }
                    else
                    {
                        logs.CreateLogger(typeof(BillingPayments)).LogWarning(
                            "A Stripe event for order {TransactionRef} does not match it; nothing was activated.", payment.TransactionRef);
                    }
                }
            }
        }

        return TypedResults.Ok();
    }

    // ---------------- Internal Helpers ----------------

    private static PaymentTransaction CreatePendingPayment(
        Guid userId, Guid subscriptionId, BillingPlan plan, PaymentProvider provider,
        decimal amount, string currency, string txRef, DateTime nowUtc) => new()
    {
        UserId = userId,
        SubscriptionId = subscriptionId,
        Plan = plan,
        Provider = provider,
        Status = PaymentStatus.Pending,
        Amount = amount,
        Currency = currency,
        TransactionRef = txRef,
        CreatedAtUtc = nowUtc,
    };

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
            EnforcementEnabled: IsEnforcementEnabled(config),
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

    private static string ResolveReturnBaseUrl(string? requested, IConfiguration config)
    {
        var configured = config["PublicSite:BaseUrl"]?.Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        if (!string.IsNullOrWhiteSpace(requested) && Uri.TryCreate(requested, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return $"{uri.Scheme}://{uri.Authority}";
        }
        return "http://localhost:5121";
    }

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
