using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

public static partial class BillingEndpoints
{
    private static async Task<Results<Ok<StartCheckoutResponse>, ValidationProblem, ProblemHttpResult, UnauthorizedHttpResult>> StartCheckout(
        StartCheckoutRequest request,
        HttpContext http,
        PostgresDbContext db,
        AuthDbContext auth,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        IHostEnvironment env,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct) is not { } user)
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

        var payment = CreatePendingPayment(userId, sub.Id, paidPlan, provider, amount, currency, txRef, now);
        StartCheckoutResponse checkout;
        switch (provider)
        {
            case PaymentProvider.Manual:
                if (!IsSandboxTestModeEnabled(config, env))
                {
                    return TypedResults.Problem("Sandbox test checkout is disabled in production.", statusCode: StatusCodes.Status403Forbidden);
                }

                db.Entry(sub).State = EntityState.Detached;
                await BillingPayments.CompleteSandboxAsync(db, payment, now, ct);
                return TypedResults.Ok(new StartCheckoutResponse(payment.Id, txRef, provider.ToString(), CompletedImmediately: true));

            case PaymentProvider.ESewa:
                var esewa = ReadESewa(config);
                if (!esewa.Enabled) return NotConfigured("eSewa");
                checkout = CreateESewaForm(payment, esewa, returnBase);
                break;

            case PaymentProvider.Khalti:
            case PaymentProvider.Stripe:
                using (var message = CreateCheckoutRequest(payment, spec, user, returnBase, config))
                {
                    if (message is null) return NotConfigured(provider == PaymentProvider.Stripe ? "Stripe card" : "Khalti");

                    var session = await StartSessionAsync(httpFactory, message, provider, ct);
                    if (session is null)
                    {
                        return TypedResults.Problem($"{provider} could not start the checkout session. Please try again.",
                            statusCode: StatusCodes.Status502BadGateway);
                    }

                    payment.ProviderRef = session.Reference;
                    checkout = new StartCheckoutResponse(payment.Id, txRef, provider.ToString(), RedirectUrl: session.RedirectUrl);
                }
                break;

            default:
                return Invalid("provider", "Unsupported checkout provider.");
        }

        db.PaymentTransactions.Add(payment);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(checkout);
    }

    private static ProblemHttpResult NotConfigured(string provider) =>
        TypedResults.Problem($"{provider} payments are not configured on this server yet.", statusCode: StatusCodes.Status503ServiceUnavailable);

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

    private static StartCheckoutResponse CreateESewaForm(PaymentTransaction payment, ESewaConfig esewa, string returnBase)
    {
        var amount = payment.Amount;
        var txRef = payment.TransactionRef;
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
            ["success_url"] = $"{returnBase}/billing/callback/esewa",
            ["failure_url"] = $"{returnBase}/billing/callback/esewa?failed=1",
            ["signed_field_names"] = "total_amount,transaction_uuid,product_code",
            ["signature"] = sig,
        };

        return new StartCheckoutResponse(
            payment.Id, txRef, payment.Provider.ToString(),
            FormActionUrl: esewa.FormUrl,
            FormFields: fields);
    }

    private static HttpRequestMessage? CreateCheckoutRequest(
        PaymentTransaction payment, BillingPlanSpec spec, AppUser user, string returnBase, IConfiguration config)
    {
        if (payment.Provider == PaymentProvider.Khalti)
        {
            var khalti = ReadKhalti(config);
            if (!khalti.Enabled) return null;

            var msg = new HttpRequestMessage(HttpMethod.Post, $"{khalti.BaseUrl}/epayment/initiate/");
            msg.Headers.Authorization = new AuthenticationHeaderValue("Key", khalti.SecretKey);
            msg.Content = JsonContent.Create(new
            {
                return_url = $"{returnBase}/billing/callback/khalti",
                website_url = returnBase,
                amount = BillingPayments.MinorUnits(payment.Amount),
                purchase_order_id = payment.TransactionRef,
                purchase_order_name = $"Rudhra Lekha {spec.Name} ({spec.BillingCycle})",
                customer_info = new { name = user.DisplayName ?? user.Email, email = user.Email },
            });
            return msg;
        }

        var stripe = ReadStripe(config);
        if (!stripe.Enabled) return null;

        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/checkout/sessions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stripe.SecretKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["mode"] = "payment",
            ["client_reference_id"] = payment.TransactionRef,
            ["customer_email"] = user.Email ?? string.Empty,
            ["success_url"] = $"{returnBase}/billing/callback/stripe?session_id={{CHECKOUT_SESSION_ID}}",
            ["cancel_url"] = $"{returnBase}/billing?cancelled=1",
            ["line_items[0][price_data][currency]"] = "usd",
            ["line_items[0][price_data][unit_amount]"] = BillingPayments.MinorUnits(payment.Amount).ToString(CultureInfo.InvariantCulture),
            ["line_items[0][price_data][product_data][name]"] = $"Rudhra Lekha — {spec.Name} ({spec.BillingCycle})",
            ["line_items[0][quantity]"] = "1",
        });
        return request;
    }

    private sealed record CheckoutSession(string Reference, string RedirectUrl);

    private static async Task<CheckoutSession?> StartSessionAsync(
        IHttpClientFactory factory, HttpRequestMessage message, PaymentProvider provider, CancellationToken ct)
    {
        var (idField, urlField) = provider == PaymentProvider.Khalti ? ("pidx", "payment_url") : ("id", "url");
        try
        {
            using var client = factory.CreateClient(GatewayHttpClient);
            using var response = await client.SendAsync(message, ct);
            if (!response.IsSuccessStatusCode) return null;

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var reference = BillingPayments.Text(doc.RootElement, idField);
            var redirect = BillingPayments.Text(doc.RootElement, urlField);
            if (string.IsNullOrWhiteSpace(reference) || reference.Length > PaymentTransaction.ProviderRefMaxLength
                || !Uri.TryCreate(redirect, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                return null;
            }

            return new CheckoutSession(reference, redirect);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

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
}
