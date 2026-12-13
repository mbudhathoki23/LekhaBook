using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

/// <summary>What the gateway says about one order.</summary>
public enum GatewayState
{
    Paid,
    NotPaid,
    Unreachable,
}

/// <param name="Reference">The gateway's own transaction number, when it replaces the one stored at checkout.</param>
public sealed record GatewayAnswer(GatewayState State, string? Reference = null, string? Status = null);

/// <summary>
/// The one way an order becomes a plan: ask the gateway, then complete it. The callback page, the Stripe webhook,
/// "check this payment" and the background recheck all go through here, so none of them can activate on the
/// browser's word alone or count the same order twice.
/// </summary>
public static class BillingPayments
{
    /// <summary>
    /// Orders older than this are only checked when the customer asks: a gateway's payment page expires well within
    /// it. The two limits keep abandoned checkouts, which cost nothing to make, from flooding the gateways, and one
    /// account's from crowding out other customers'.
    /// </summary>
    private static readonly TimeSpan RecheckWindow = TimeSpan.FromHours(2);

    private const int RechecksPerUser = 3;

    private const int RechecksPerRound = 100;

    /// <summary>Asks the gateway about the order, using only what was stored when it was made.</summary>
    public static async Task<GatewayAnswer> AskAsync(
        PaymentTransaction payment, IHttpClientFactory http, IConfiguration config, ILogger log, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient(BillingEndpoints.GatewayHttpClient);
            return payment.Provider switch
            {
                PaymentProvider.ESewa => await AskESewaAsync(payment, client, BillingEndpoints.ReadESewa(config), ct),
                PaymentProvider.Khalti => await AskKhaltiAsync(payment, client, BillingEndpoints.ReadKhalti(config), ct),
                PaymentProvider.Stripe => await AskStripeAsync(payment, client, BillingEndpoints.ReadStripe(config), ct),
                _ => new(GatewayState.Unreachable),
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            log.LogWarning(ex, "Could not ask {Provider} about order {TransactionRef}.", payment.Provider, payment.TransactionRef);
            return new(GatewayState.Unreachable);
        }
    }

    /// <summary>
    /// Marks a paid order completed and gives the customer its time, once. The order is claimed and the subscription
    /// locked in one transaction, so two confirmations of one order count once, and two orders both count.
    /// </summary>
    /// <returns>False if the order was already dealt with.</returns>
    public static async Task<bool> CompleteAsync(
        PostgresDbContext db, Guid paymentId, string? reference, DateTime nowUtc, CancellationToken ct = default)
    {
        // Nothing read before this transaction may be saved back.
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var claimed = await db.PaymentTransactions
            .Where(p => p.Id == paymentId && p.Status == PaymentStatus.Pending)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.Status, PaymentStatus.Completed)
                .SetProperty(p => p.CompletedAtUtc, nowUtc)
                .SetProperty(p => p.ProviderRef, p => reference ?? p.ProviderRef), ct);
        if (claimed == 0)
        {
            return false;
        }

        var payment = await db.PaymentTransactions.AsNoTracking().SingleAsync(p => p.Id == paymentId, ct);

        await ApplyPlanAsync(db, payment, nowUtc, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    // The enabled sandbox is the only path that creates and completes an order in the same transaction.
    internal static async Task CompleteSandboxAsync(PostgresDbContext db, PaymentTransaction payment, DateTime nowUtc, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        payment.Status = PaymentStatus.Completed;
        payment.ProviderRef = $"SANDBOX-{Guid.CreateVersion7():N}";
        payment.CompletedAtUtc = nowUtc;
        db.PaymentTransactions.Add(payment);
        await ApplyPlanAsync(db, payment, nowUtc, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task ApplyPlanAsync(PostgresDbContext db, PaymentTransaction payment, DateTime nowUtc, CancellationToken ct)
    {
        // The checkout may have read a trial before another payment committed. Always apply to the locked row.
        var subscription = await LockSubscriptionAsync(db, payment.UserId, nowUtc, ct);
        if (subscription.Id != payment.SubscriptionId)
        {
            throw new InvalidOperationException("The order belongs to a different subscription.");
        }

        db.Attach(subscription);
        BillingCatalog.ApplyPaidPlan(subscription, payment.Plan, payment.Provider, nowUtc);
        await db.SaveChangesAsync(ct);
    }

    internal static async Task<Subscription> LockSubscriptionAsync(
        PostgresDbContext db, Guid userId, DateTime nowUtc, CancellationToken ct = default)
    {
        var subscriptions = db.Subscriptions.Where(s => s.UserId == userId);
        await subscriptions.ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdatedAtUtc, nowUtc), ct);
        return await subscriptions.AsNoTracking().SingleAsync(ct);
    }

    /// <summary>Activates recent orders that were paid although the customer's browser never came back.</summary>
    /// <returns>How many were activated.</returns>
    public static async Task<int> RecheckPendingAsync(
        PostgresDbContext db, IHttpClientFactory http, IConfiguration config, TimeProvider clock, ILogger log, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime - RecheckWindow;
        var recent = db.PaymentTransactions.AsNoTracking()
            .Where(p => p.Status == PaymentStatus.Pending && p.CreatedAtUtc >= since);
        var pending = await recent.Select(p => p.UserId).Distinct()
            .SelectMany(userId => recent.Where(p => p.UserId == userId)
                .OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id).Take(RechecksPerUser))
            .OrderByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
            .Take(RechecksPerRound)
            .ToListAsync(ct);

        var activated = 0;
        foreach (var payment in pending)
        {
            var answer = await AskAsync(payment, http, config, log, ct);
            if (answer.State == GatewayState.Paid
                && await CompleteAsync(db, payment.Id, answer.Reference, clock.GetUtcNow().UtcDateTime, ct))
            {
                activated++;
            }
        }

        return activated;
    }

    /// <summary>True when a Stripe checkout session is a paid one for exactly this order.</summary>
    public static bool IsPaidStripeSession(JsonElement session, PaymentTransaction payment) =>
        Text(session, "payment_status") == "paid"
        && Text(session, "id") == payment.ProviderRef
        && Text(session, "client_reference_id") == payment.TransactionRef
        && Number(session, "amount_total") == MinorUnits(payment.Amount)
        && string.Equals(Text(session, "currency"), payment.Currency, StringComparison.OrdinalIgnoreCase);

    public static long MinorUnits(decimal amount) => (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

    private static async Task<GatewayAnswer> AskESewaAsync(
        PaymentTransaction payment, HttpClient client, BillingEndpoints.ESewaConfig esewa, CancellationToken ct)
    {
        if (!esewa.Enabled)
        {
            return new(GatewayState.Unreachable);
        }

        var url = $"{esewa.StatusUrl}?product_code={Uri.EscapeDataString(esewa.ProductCode)}"
            + $"&total_amount={Uri.EscapeDataString(PaymentSignatures.FormatESewaAmount(payment.Amount))}"
            + $"&transaction_uuid={Uri.EscapeDataString(payment.TransactionRef)}";
        using var response = await client.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            return new(GatewayState.Unreachable);
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var status = Text(root, "status");
        var paid = status == "COMPLETE"
            && Text(root, "transaction_uuid") == payment.TransactionRef
            && (!root.TryGetProperty("product_code", out _) || Text(root, "product_code") == esewa.ProductCode)
            && Number(root, "total_amount") == payment.Amount;
        return new(paid ? GatewayState.Paid : GatewayState.NotPaid, paid ? Text(root, "ref_id") : null, status);
    }

    private static async Task<GatewayAnswer> AskKhaltiAsync(
        PaymentTransaction payment, HttpClient client, BillingEndpoints.KhaltiConfig khalti, CancellationToken ct)
    {
        if (!khalti.Enabled || payment.ProviderRef is null)
        {
            return new(GatewayState.Unreachable);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{khalti.BaseUrl}/epayment/lookup/");
        request.Headers.Authorization = new AuthenticationHeaderValue("Key", khalti.SecretKey);
        request.Content = JsonContent.Create(new { pidx = payment.ProviderRef });
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            return new(GatewayState.Unreachable);
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var status = Text(doc.RootElement, "status");
        var paid = status == "Completed"
            && Text(doc.RootElement, "pidx") == payment.ProviderRef
            && Number(doc.RootElement, "total_amount") == MinorUnits(payment.Amount);

        // The pidx stays as the stored reference: the return page is looked up by it, including on a reload.
        return new(paid ? GatewayState.Paid : GatewayState.NotPaid, Status: status);
    }

    private static async Task<GatewayAnswer> AskStripeAsync(
        PaymentTransaction payment, HttpClient client, BillingEndpoints.StripeConfig stripe, CancellationToken ct)
    {
        if (!stripe.Enabled || payment.ProviderRef is null)
        {
            return new(GatewayState.Unreachable);
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"https://api.stripe.com/v1/checkout/sessions/{Uri.EscapeDataString(payment.ProviderRef)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stripe.SecretKey);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            return new(GatewayState.Unreachable);
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return new(
            IsPaidStripeSession(doc.RootElement, payment) ? GatewayState.Paid : GatewayState.NotPaid,
            Status: Text(doc.RootElement, "payment_status"));
    }

    internal static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static decimal? Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(
                value.GetString()!.Replace(",", string.Empty), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }
}

/// <summary>
/// Every few minutes, activates recent orders the gateway says were paid. Off when no gateway is enabled, or when
/// <c>Billing:RecheckMinutes</c> is 0.
/// </summary>
public sealed class BillingRecheckService(
    IServiceScopeFactory scopes,
    IHttpClientFactory http,
    IConfiguration config,
    TimeProvider clock,
    ILogger<BillingRecheckService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = config.GetValue("Billing:RecheckMinutes", 5);
        if (minutes <= 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!BillingEndpoints.AnyGatewayEnabled(config))
            {
                continue;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
                await BillingPayments.RecheckPendingAsync(db, http, config, clock, log, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // An error here must not stop the server; the next round tries again.
                log.LogError(ex, "Rechecking pending payments failed.");
            }
        }
    }
}
