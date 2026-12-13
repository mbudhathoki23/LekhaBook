using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RudhraLekha.Api.Endpoints;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>
/// Money and activation: a plan is given exactly when the gateway says the order was paid, once, and the customer
/// is not left unactivated. The gateways are faked; nothing leaves the machine.
/// </summary>
public sealed class BillingPaymentTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    private const string ESewaSecret = "test-esewa-secret";
    private const string WebhookSecret = "whsec_test_secret";

    [PostgresFact]
    public Task A_bad_stripe_checkout_response_never_creates_an_order() =>
        CheckFailedCheckoutAsync("Stripe", "id", "url");

    [PostgresFact]
    public Task A_bad_khalti_checkout_response_never_creates_an_order() =>
        CheckFailedCheckoutAsync("Khalti", "pidx", "payment_url");

    private async Task CheckFailedCheckoutAsync(string provider, string reference, string url)
    {
        await using var shop = await ShopAsync();
        string Reply(object id, string redirect) => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [reference] = id,
            [url] = redirect,
        });
        const string validRedirect = "https://pay.example.test/session";
        Func<HttpResponseMessage>[] replies =
        [
            () => new(HttpStatusCode.ServiceUnavailable),
            () => new(HttpStatusCode.OK) { Content = new StringContent("not-json") },
            () => new(HttpStatusCode.OK) { Content = new StringContent("[]") },
            () => new(HttpStatusCode.OK) { Content = new StringContent(Reply(123, validRedirect)) },
            () => new(HttpStatusCode.OK) { Content = new StringContent(Reply(new string('x', 257), validRedirect)) },
            () => new(HttpStatusCode.OK) { Content = new StringContent(Reply("test", "missing host")) },
            () => throw new HttpRequestException("Gateway unavailable"),
            () => throw new TaskCanceledException("Gateway timed out"),
        ];

        var codes = new List<HttpStatusCode>();
        foreach (var reply in replies)
        {
            shop.Gateway.Checkout = reply;
            using var response = await shop.Client.PostAsJsonAsync("/api/billing/checkout", new StartCheckoutRequest("ProMonthly", provider));
            codes.Add(response.StatusCode);
        }

        Assert.All(codes, statusCode => Assert.Equal(HttpStatusCode.BadGateway, statusCode));
        var status = await shop.StatusAsync();
        Assert.Equal("Trial", status.Plan);
        Assert.Empty(status.History);
    }

    [PostgresFact]
    public async Task A_malformed_signed_stripe_event_is_rejected_without_changing_the_plan()
    {
        await using var shop = await ShopAsync();
        foreach (var payload in new[] { "invalid", "[]", """{"type":42}""", """{"type":"checkout.session.completed","data":null}""" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, await shop.SendWebhookAsync(payload));
        }

        Assert.Equal(HttpStatusCode.OK, await shop.SendWebhookAsync("""{"type":"unrelated.event"}"""));
        Assert.Equal("Trial", (await shop.StatusAsync()).Plan);
    }

    [PostgresFact]
    public async Task A_completed_lookup_for_a_different_khalti_order_is_not_confirmation()
    {
        await using var shop = await ShopAsync();
        var pidx = await shop.KhaltiCheckoutAsync("ProMonthly");
        shop.Gateway.WrongOrder = true;
        using var reply = await shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: pidx));
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        var status = await shop.StatusAsync();
        Assert.Equal("Trial", status.Plan);
        Assert.Equal("Pending", Assert.Single(status.History).Status);
    }

    [PostgresFact]
    public async Task An_esewa_lookup_for_a_different_product_does_not_activate_the_order()
    {
        await using var shop = await ShopAsync();
        var start = await shop.CheckoutAsync("ProMonthly", "ESewa");
        shop.Gateway.ESewaStatus = "COMPLETE";
        shop.Gateway.WrongOrder = true;
        using var reply = await shop.CheckAsync(start.PaymentId);
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        var status = await shop.StatusAsync();
        Assert.Equal("Trial", status.Plan);
        Assert.Equal("Pending", Assert.Single(status.History).Status);
    }

    [PostgresFact]
    public async Task Two_sandbox_orders_renew_the_plan_twice_even_if_they_read_the_same_trial()
    {
        var reads = new ConcurrentTrialReads();
        await using var shop = await ShopAsync(new() { ["Billing:AllowSandboxTestMode"] = "true" }, reads);
        Assert.Equal("Trial", (await shop.StatusAsync()).Plan);
        reads.Enabled = true;
        await Task.WhenAll(shop.CheckoutAsync("ProMonthly", "Manual"), shop.CheckoutAsync("ProMonthly", "Manual"));
        var status = await shop.StatusAsync();
        Assert.Equal(2, status.History.Count);
        Assert.Equal(60, status.DaysRemaining);
    }

    // Both requests have observed the original plan before either can apply the renewal.
    private sealed class ConcurrentTrialReads : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _readers;
        public bool Enabled { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (Enabled && command.CommandText.Contains("FROM \"Subscriptions\"", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _readers) == 2) _ready.TrySetResult();
                await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            return result;
        }
    }

    [PostgresFact]
    public async Task An_esewa_callback_that_does_not_sign_the_status_activates_nothing()
    {
        await using var shop = await ShopAsync();
        var start = await shop.CheckoutAsync("BusinessYearly", "ESewa");
        shop.Gateway.ESewaStatus = "COMPLETE";
        var fields = start.FormFields!;

        // Only what checkout itself handed out, signed over the three request fields.
        var response = await shop.VerifyAsync(new VerifyPaymentRequest("ESewa", ESewaData: Encode(new()
        {
            ["transaction_code"] = "NONE",
            ["status"] = "COMPLETE",
            ["total_amount"] = fields["total_amount"],
            ["transaction_uuid"] = fields["transaction_uuid"],
            ["product_code"] = fields["product_code"],
            ["signed_field_names"] = fields["signed_field_names"],
            ["signature"] = fields["signature"],
        })));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Trial", (await shop.StatusAsync()).Plan);
    }

    [PostgresFact]
    public async Task A_signed_callback_still_needs_the_gateway_to_agree()
    {
        await using var shop = await ShopAsync();
        var start = await shop.CheckoutAsync("ProMonthly", "ESewa");

        var pending = await shop.VerifyAsync(new VerifyPaymentRequest("ESewa", ESewaData: SignedCallback(start)));
        shop.Gateway.ESewaStatus = "COMPLETE";
        var paid = await shop.VerifyAsync(new VerifyPaymentRequest("ESewa", ESewaData: SignedCallback(start)));

        Assert.Equal(HttpStatusCode.BadRequest, pending.StatusCode);
        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        Assert.Equal("ProMonthly", (await shop.StatusAsync()).Plan);
    }

    [PostgresFact]
    public async Task A_payment_whose_browser_never_came_back_is_activated_by_checking_it_once()
    {
        await using var shop = await ShopAsync();
        var start = await shop.CheckoutAsync("ProMonthly", "ESewa");

        var notYet = await shop.CheckAsync(start.PaymentId);
        shop.Gateway.ESewaStatus = "COMPLETE";
        var found = await shop.CheckAsync(start.PaymentId);
        var first = await shop.StatusAsync();
        var again = await shop.CheckAsync(start.PaymentId);

        Assert.Equal(HttpStatusCode.BadRequest, notYet.StatusCode);
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("ProMonthly", first.Plan);
        Assert.Equal(first.CurrentPeriodEndUtc, (await shop.StatusAsync()).CurrentPeriodEndUtc);
    }

    [PostgresFact]
    public async Task Another_user_cannot_check_someone_elses_payment()
    {
        await using var shop = await ShopAsync();
        await using var other = await ShopAsync();
        var start = await shop.CheckoutAsync("ProMonthly", "ESewa");

        Assert.Equal(HttpStatusCode.NotFound, (await other.CheckAsync(start.PaymentId)).StatusCode);
    }

    [PostgresFact]
    public async Task Esewa_returns_to_a_path_without_a_query_and_is_asked_at_its_documented_address()
    {
        await using var shop = await ShopAsync(new() { ["Billing:ESewa:UseSandbox"] = "false" });
        var start = await shop.CheckoutAsync("ProMonthly", "ESewa");

        await shop.VerifyAsync(new VerifyPaymentRequest("ESewa", ESewaData: SignedCallback(start)));

        Assert.EndsWith("/billing/callback/esewa", start.FormFields!["success_url"]);
        Assert.DoesNotContain('?', start.FormFields["success_url"]);
        Assert.Contains(shop.Gateway.Requested, u => u.StartsWith("https://esewa.com.np/api/epay/transaction/status/?", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Reloading_a_successful_khalti_return_still_succeeds_and_adds_nothing()
    {
        await using var shop = await ShopAsync();
        var pidx = await shop.KhaltiCheckoutAsync("ProMonthly");

        var first = await shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: pidx));
        var end = (await shop.StatusAsync()).CurrentPeriodEndUtc;
        var second = await shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: pidx));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(end, (await shop.StatusAsync()).CurrentPeriodEndUtc);
    }

    [PostgresFact]
    public async Task Two_orders_paid_at_the_same_time_both_count()
    {
        await using var shop = await ShopAsync();
        var one = await shop.KhaltiCheckoutAsync("ProMonthly");
        var two = await shop.KhaltiCheckoutAsync("ProMonthly");
        shop.Gateway.HoldLookupsUntil = 2;

        var results = await Task.WhenAll(
            shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: one)),
            shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: two)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(60, (await shop.StatusAsync()).DaysRemaining);
    }

    [PostgresFact]
    public async Task The_same_order_confirmed_twice_at_once_counts_once()
    {
        await using var shop = await ShopAsync();
        var pidx = await shop.KhaltiCheckoutAsync("ProMonthly");
        shop.Gateway.HoldLookupsUntil = 2;

        var results = await Task.WhenAll(
            shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: pidx)),
            shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: pidx)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(30, (await shop.StatusAsync()).DaysRemaining);
    }

    [PostgresFact]
    public async Task First_requests_arriving_together_all_succeed()
    {
        await using var shop = await ShopAsync();
        for (var round = 0; round < 3; round++)
        {
            await using var fresh = await ShopAsync();
            var codes = await Task.WhenAll(Enumerable.Range(0, 6)
                .Select(async _ => (await fresh.Client.GetAsync("/api/billing/status")).StatusCode));

            Assert.All(codes, c => Assert.Equal(HttpStatusCode.OK, c));
        }
    }

    [PostgresFact]
    public async Task A_stripe_event_for_a_different_amount_activates_nothing()
    {
        await using var shop = await ShopAsync();
        var start = await shop.CheckoutAsync("BusinessYearly", "Stripe");

        await shop.WebhookAsync("checkout.session.completed", shop.Gateway.LastSessionId, start.TransactionRef, amountTotal: 100);
        await shop.WebhookAsync("checkout.session.completed", "cs_some_other_session", start.TransactionRef, amountTotal: 9900);

        Assert.Equal("Trial", (await shop.StatusAsync()).Plan);
    }

    [PostgresFact]
    public async Task A_delayed_stripe_payment_is_activated_when_it_succeeds()
    {
        await using var shop = await ShopAsync();
        var start = await shop.CheckoutAsync("BusinessYearly", "Stripe");

        await shop.WebhookAsync("checkout.session.completed", shop.Gateway.LastSessionId, start.TransactionRef, 9900, "unpaid");
        var before = await shop.StatusAsync();
        await shop.WebhookAsync("checkout.session.async_payment_succeeded", shop.Gateway.LastSessionId, start.TransactionRef, 9900);

        Assert.Equal("Trial", before.Plan);
        Assert.Equal("BusinessYearly", (await shop.StatusAsync()).Plan);
    }

    [PostgresFact]
    public async Task The_background_recheck_activates_a_paid_order_once()
    {
        await using var shop = await ShopAsync();
        await shop.CheckoutAsync("ProMonthly", "ESewa");

        // The sweep covers every customer in this shared database, so only this one's plan is judged.
        await shop.RecheckAllAsync();
        var unpaid = await shop.StatusAsync();
        shop.Gateway.ESewaStatus = "COMPLETE";
        await shop.RecheckAllAsync();
        var paid = await shop.StatusAsync();
        await shop.RecheckAllAsync();

        Assert.Equal("Trial", unpaid.Plan);
        Assert.Equal(("ProMonthly", 30), (paid.Plan, paid.DaysRemaining));
        Assert.Equal(paid.CurrentPeriodEndUtc, (await shop.StatusAsync()).CurrentPeriodEndUtc);
    }

    [PostgresFact]
    public async Task One_accounts_abandoned_orders_are_not_all_rechecked()
    {
        await using var shop = await ShopAsync();
        for (var i = 0; i < 6; i++)
        {
            await shop.CheckoutAsync("ProMonthly", "ESewa");
        }

        await shop.RecheckAllAsync();

        var mine = (await shop.StatusAsync()).History.Select(h => h.TransactionRef).ToList();
        Assert.Equal(3, shop.Gateway.Requested.Count(url => mine.Any(url.Contains)));
    }

    [PostgresFact]
    public async Task Staff_are_told_the_owner_pays_for_the_business()
    {
        await using var shop = await ShopAsync(new() { ["Billing:EnforceLimits"] = "true" });
        var company = (await (await shop.Client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Pasal")))
            .Content.ReadFromJsonAsync<CompanySummary>())!.CompanyId;
        var manager = await api.NewUserAsync("partner" + Guid.NewGuid().ToString("N")[..6]);
        var invitation = (await (await shop.Client.PostAsJsonAsync($"/api/companies/{company}/invitations",
            new InviteRequest(manager.Email, "Partner", "Partner"))).Content.ReadFromJsonAsync<InviteResponse>())!;
        using var managers = shop.ClientFor(manager);
        (await managers.PostAsJsonAsync("/api/invitations/accept", new AcceptInvitationRequest(invitation.Token))).EnsureSuccessStatusCode();
        await shop.CheckoutAsync("ProMonthly", "Khalti");
        await shop.VerifyAsync(new VerifyPaymentRequest("Khalti", KhaltiPidx: (await shop.StatusAsync()).History[0].ProviderRef));

        var refused = await managers.PostAsJsonAsync($"/api/companies/{company}/invitations",
            new InviteRequest("someone@example.test", "Clerk", "EntryPerson"));

        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.Contains("Ask the owner", await refused.Content.ReadAsStringAsync());
    }

    // ---------------- The test shop ----------------

    private async Task<Shop> ShopAsync(Dictionary<string, string?>? extra = null, IInterceptor? interceptor = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:LekhaBook"] = api.Factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("LekhaBook"),
            ["Database:MigrateOnStartup"] = "false",
            ["PublicSite:BaseUrl"] = "https://books.example.test",
            ["Billing:ESewa:Enabled"] = "true",
            ["Billing:ESewa:UseSandbox"] = "true",
            ["Billing:ESewa:ProductCode"] = "EPAYTEST",
            ["Billing:ESewa:SecretKey"] = ESewaSecret,
            ["Billing:Khalti:Enabled"] = "true",
            ["Billing:Khalti:SecretKey"] = "test-khalti-key",
            ["Billing:Stripe:Enabled"] = "true",
            ["Billing:Stripe:SecretKey"] = "sk_test_not_real",
            ["Billing:Stripe:WebhookSecret"] = WebhookSecret,
        };
        foreach (var (key, value) in extra ?? [])
        {
            settings[key] = value;
        }

        var gateway = new FakeGateway();
        var app = new WebApplicationFactory<Program>().WithTestSettings(settings).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddHttpClient(BillingEndpoints.GatewayHttpClient).ConfigurePrimaryHttpMessageHandler(() => gateway);
            if (interceptor is not null) s.ConfigureDbContext<PostgresDbContext>(options => options.AddInterceptors(interceptor));
        }));
        var user = await api.NewUserAsync();
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = user.Http.DefaultRequestHeaders.Authorization;
        return new Shop(app, client, gateway);
    }

    private static string Encode(Dictionary<string, string> payload) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));

    /// <summary>What eSewa sends back: signed over the documented response fields.</summary>
    private static string SignedCallback(StartCheckoutResponse start)
    {
        const string names = "transaction_code,status,total_amount,transaction_uuid,product_code,signed_field_names";
        var amount = start.FormFields!["total_amount"];
        var message = $"transaction_code=0007ABC,status=COMPLETE,total_amount={amount},transaction_uuid={start.TransactionRef},product_code=EPAYTEST,signed_field_names={names}";
        return Encode(new()
        {
            ["transaction_code"] = "0007ABC",
            ["status"] = "COMPLETE",
            ["total_amount"] = amount,
            ["transaction_uuid"] = start.TransactionRef,
            ["product_code"] = "EPAYTEST",
            ["signed_field_names"] = names,
            ["signature"] = PaymentSignatures.ComputeHmacSha256Base64(message, ESewaSecret),
        });
    }

    private sealed class Shop(WebApplicationFactory<Program> app, HttpClient client, FakeGateway gateway) : IAsyncDisposable
    {
        public HttpClient Client => client;

        public FakeGateway Gateway => gateway;

        public HttpClient ClientFor(ApiFixture.UserClient user)
        {
            var other = app.CreateClient();
            other.DefaultRequestHeaders.Authorization = user.Http.DefaultRequestHeaders.Authorization;
            return other;
        }

        public async Task<int> RecheckAllAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await BillingPayments.RecheckPendingAsync(
                scope.ServiceProvider.GetRequiredService<PostgresDbContext>(),
                scope.ServiceProvider.GetRequiredService<IHttpClientFactory>(),
                scope.ServiceProvider.GetRequiredService<IConfiguration>(),
                TimeProvider.System, NullLogger.Instance, CancellationToken.None);
        }

        public async Task<StartCheckoutResponse> CheckoutAsync(string plan, string provider)
        {
            var response = await client.PostAsJsonAsync("/api/billing/checkout", new StartCheckoutRequest(plan, provider));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<StartCheckoutResponse>())!;
        }

        public async Task<string> KhaltiCheckoutAsync(string plan)
        {
            var start = await CheckoutAsync(plan, "Khalti");
            return (await StatusAsync()).History.Single(h => h.Id == start.PaymentId).ProviderRef!;
        }

        public Task<HttpResponseMessage> VerifyAsync(VerifyPaymentRequest request) =>
            client.PostAsJsonAsync("/api/billing/verify", request);

        public Task<HttpResponseMessage> CheckAsync(Guid paymentId) =>
            client.PostAsync($"/api/billing/payments/{paymentId}/check", null);

        public async Task<BillingStatusResponse> StatusAsync() =>
            (await client.GetFromJsonAsync<BillingStatusResponse>("/api/billing/status"))!;

        public async Task WebhookAsync(string type, string sessionId, string reference, long amountTotal, string paymentStatus = "paid")
        {
            var body = JsonSerializer.Serialize(new
            {
                type,
                data = new { @object = new { id = sessionId, payment_status = paymentStatus, client_reference_id = reference, amount_total = amountTotal, currency = "usd" } },
            });
            Assert.Equal(HttpStatusCode.OK, await SendWebhookAsync(body));
        }

        public async Task<HttpStatusCode> SendWebhookAsync(string body)
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/billing/webhooks/stripe")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Stripe-Signature", $"t={timestamp},v1={PaymentSignatures.ComputeHmacSha256Hex($"{timestamp}.{body}", WebhookSecret)}");
            using var webhookClient = app.CreateClient();
            using var response = await webhookClient.SendAsync(request);
            return response.StatusCode;
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private sealed class FakeGateway : HttpMessageHandler
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, long> _khaltiPaisa = [];
        private int _waiting;
        private int _orders;

        public string ESewaStatus { get; set; } = "PENDING";

        /// <summary>Khalti lookups answer only once this many are waiting, so their requests overlap.</summary>
        public Func<HttpResponseMessage>? Checkout { get; set; }

        public bool WrongOrder { get; set; }

        public int HoldLookupsUntil { get; set; }

        public string LastSessionId { get; private set; } = "";

        public List<string> Requested { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            lock (Requested)
            {
                Requested.Add(url.AbsoluteUri);
            }

            if (Checkout is not null && request.Method == HttpMethod.Post) return Checkout();

            object body;
            if (url.AbsolutePath.EndsWith("/transaction/status/", StringComparison.Ordinal))
            {
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Query);
                body = new
                {
                    product_code = WrongOrder ? "OTHER" : query["product_code"].ToString(),
                    transaction_uuid = query["transaction_uuid"].ToString(),
                    total_amount = decimal.Parse(query["total_amount"].ToString(), System.Globalization.CultureInfo.InvariantCulture),
                    status = ESewaStatus,
                    ref_id = "0007G36",
                };
            }
            else if (url.AbsolutePath.EndsWith("/epayment/initiate/", StringComparison.Ordinal))
            {
                using var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var pidx = $"PIDX{Interlocked.Increment(ref _orders)}-{Guid.NewGuid():N}";
                _khaltiPaisa[pidx] = sent.RootElement.GetProperty("amount").GetInt64();
                body = new { pidx, payment_url = "https://pay.example.test/khalti" };
            }
            else if (url.AbsolutePath.EndsWith("/epayment/lookup/", StringComparison.Ordinal))
            {
                using var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var pidx = sent.RootElement.GetProperty("pidx").GetString()!;
                if (HoldLookupsUntil > 0)
                {
                    if (Interlocked.Increment(ref _waiting) == HoldLookupsUntil)
                    {
                        _all.SetResult();
                    }

                    await _all.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }

                body = new
                {
                    pidx = WrongOrder ? "different" : pidx,
                    status = "Completed",
                    total_amount = _khaltiPaisa.GetValueOrDefault(pidx),
                    transaction_id = "TXN" + pidx,
                };
            }
            else if (request.Method == HttpMethod.Post)
            {
                LastSessionId = $"cs_test_{Guid.NewGuid():N}";
                body = new { id = LastSessionId, url = "https://pay.example.test/stripe" };
            }
            else
            {
                body = new { id = url.Segments[^1], payment_status = "unpaid" };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }
}
