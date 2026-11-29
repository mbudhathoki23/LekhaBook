using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using LekhaBook.Data.Postgres;
using LekhaBook.Domain;
using Microsoft.EntityFrameworkCore;

namespace LekhaBook.Api.Endpoints;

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

        // The update locks the subscription until commit, so it is read after any other payment has been applied.
        await db.Subscriptions.Where(s => s.Id == payment.SubscriptionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdatedAtUtc, nowUtc), ct);
        var subscription = await db.Subscriptions.SingleAsync(s => s.Id == payment.SubscriptionId, ct);
        BillingCatalog.ApplyPaidPlan(subscription, payment.Plan, payment.Provider, nowUtc);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Activates recent orders that were paid although the customer's browser never came back.</summary>
    /// <returns>How many were activated.</returns>
    public static async Task<int> RecheckPendingAsync(
        PostgresDbContext db, IHttpClientFactory http, IConfiguration config, TimeProvider clock, ILogger log, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime - RecheckWindow;
        var recent = await db.PaymentTransactions.AsNoTracking()
            .Where(p => p.Status == PaymentStatus.Pending && p.CreatedAtUtc >= since)
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToListAsync(ct);
        var pending = recent.GroupBy(p => p.UserId)
            .SelectMany(mine => mine.Take(RechecksPerUser))
            .OrderByDescending(p => p.CreatedAtUtc)
            .Take(RechecksPerRound);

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
        var paid = status == "Completed" && Number(doc.RootElement, "total_amount") == MinorUnits(payment.Amount);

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

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static decimal? Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDecimal(),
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
            if (!BillingEndpoints.ReadESewa(config).Enabled
                && !BillingEndpoints.ReadKhalti(config).Enabled
                && !BillingEndpoints.ReadStripe(config).Enabled)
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
