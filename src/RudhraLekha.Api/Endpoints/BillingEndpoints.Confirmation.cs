using System.Globalization;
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
        var payload = await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
        var sigHeader = request.Headers["Stripe-Signature"].ToString();
        var now = clock.GetUtcNow().UtcDateTime;

        if (!PaymentSignatures.VerifyStripeWebhookSignature(payload, sigHeader, stripe.WebhookSecret, now))
        {
            return TypedResults.BadRequest();
        }

        JsonElement webhook;
        try
        {
            webhook = JsonSerializer.Deserialize<JsonElement>(payload);
        }
        catch (JsonException)
        {
            return TypedResults.BadRequest();
        }

        if (BillingPayments.Text(webhook, "type") is not { } eventType) return TypedResults.BadRequest();
        // Delayed methods are unpaid when checkout completes and report success later.
        if (eventType is not ("checkout.session.completed" or "checkout.session.async_payment_succeeded"))
        {
            return TypedResults.Ok();
        }

        if (!webhook.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("object", out var session) || session.ValueKind != JsonValueKind.Object)
        {
            return TypedResults.BadRequest();
        }

        var clientRef = BillingPayments.Text(session, "client_reference_id");
        if (BillingPayments.Text(session, "payment_status") != "paid" || string.IsNullOrWhiteSpace(clientRef))
        {
            return TypedResults.Ok();
        }

        var payment = await db.PaymentTransactions.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Provider == PaymentProvider.Stripe && p.TransactionRef == clientRef);
        var log = logs.CreateLogger(typeof(BillingPayments));
        if (payment is null)
        {
            log.LogWarning("A paid Stripe event refers to an unknown order {TransactionRef}.", clientRef);
        }
        else if (payment.Status == PaymentStatus.Pending)
        {
            if (BillingPayments.IsPaidStripeSession(session, payment))
            {
                await BillingPayments.CompleteAsync(db, payment.Id, reference: null, now);
            }
            else
            {
                log.LogWarning("The Stripe event did not match order {TransactionRef}.", payment.TransactionRef);
            }
        }

        return TypedResults.Ok();
    }
}
