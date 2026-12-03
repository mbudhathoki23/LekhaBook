using System.Net;
using System.Net.Http.Json;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Plan limits hold on every way into a business, and a server set up wrongly says so.</summary>
public sealed class BillingLimitTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    [PostgresFact]
    public async Task Moving_offline_books_online_counts_towards_the_business_limit()
    {
        await using var app = App();
        using var owner = await ClientAsync(app);
        await BuyAsync(owner, "ProMonthly"); // three businesses
        var first = Guid.CreateVersion7();
        Assert.Equal(HttpStatusCode.Created, (await MigrateAsync(owner, first)).StatusCode);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await CreateAsync(owner)).StatusCode);
        }

        var fourth = await MigrateAsync(owner, Guid.CreateVersion7());
        var again = await MigrateAsync(owner, first); // finishing an earlier upload is still allowed

        Assert.Equal(HttpStatusCode.PaymentRequired, fourth.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(3, (await owner.GetFromJsonAsync<MeResponse>("/api/me"))!.Companies.Count);
    }

    [PostgresFact]
    public async Task Two_businesses_created_at_once_cannot_share_the_last_place()
    {
        await using var app = App();
        for (var round = 0; round < 3; round++)
        {
            using var owner = await ClientAsync(app);
            await BuyAsync(owner, "ProMonthly");
            await CreateAsync(owner);
            await CreateAsync(owner);

            var both = await Task.WhenAll(CreateAsync(owner), CreateAsync(owner));

            Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.PaymentRequired));
        }
    }

    [PostgresFact]
    public async Task Invitations_sent_while_there_was_room_cannot_overfill_a_business()
    {
        await using var app = App();
        using var owner = await ClientAsync(app); // on trial: three members
        var company = (await (await CreateAsync(owner)).Content.ReadFromJsonAsync<CompanySummary>())!.CompanyId;
        var invited = new List<(HttpClient Client, string Token)>();
        for (var i = 0; i < 3; i++)
        {
            invited.Add(await InviteAsync(app, owner, company));
        }

        var codes = new List<HttpStatusCode>();
        foreach (var (client, token) in invited)
        {
            codes.Add((await client.PostAsJsonAsync("/api/invitations/accept", new AcceptInvitationRequest(token))).StatusCode);
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.PaymentRequired], codes);
    }

    [PostgresFact]
    public async Task Joining_a_business_whose_plan_expired_says_so()
    {
        await using var app = App();
        var boss = await api.NewUserAsync();
        using var owner = As(app, boss);
        var company = (await (await CreateAsync(owner)).Content.ReadFromJsonAsync<CompanySummary>())!.CompanyId;
        var invited = await InviteAsync(app, owner, company);
        var me = (await owner.GetFromJsonAsync<MeResponse>("/api/me"))!;
        await ExecuteAsync($"""UPDATE "Subscriptions" SET "CurrentPeriodEndUtc" = now() - interval '1 day' WHERE "UserId" = '{me.UserId}'""");

        var response = await invited.Client.PostAsJsonAsync("/api/invitations/accept", new AcceptInvitationRequest(invited.Token));

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains("expired", await response.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task Two_invitations_accepted_at_once_cannot_share_the_last_place()
    {
        await using var app = App();
        for (var round = 0; round < 3; round++)
        {
            using var owner = await ClientAsync(app);
            var company = (await (await CreateAsync(owner)).Content.ReadFromJsonAsync<CompanySummary>())!.CompanyId;
            var first = await InviteAsync(app, owner, company);
            var one = await InviteAsync(app, owner, company);
            var two = await InviteAsync(app, owner, company);
            (await first.Client.PostAsJsonAsync("/api/invitations/accept", new AcceptInvitationRequest(first.Token))).EnsureSuccessStatusCode();

            var both = await Task.WhenAll(
                one.Client.PostAsJsonAsync("/api/invitations/accept", new AcceptInvitationRequest(one.Token)),
                two.Client.PostAsJsonAsync("/api/invitations/accept", new AcceptInvitationRequest(two.Token)));

            Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.OK));
        }
    }

    [PostgresFact]
    public async Task Checkout_is_limited_for_each_user()
    {
        await using var app = App(new() { ["RateLimits:BillingPerMinute"] = "3" });
        using var one = await ClientAsync(app);
        using var other = await ClientAsync(app);
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            codes.Add((await one.PostAsJsonAsync("/api/billing/checkout", new StartCheckoutRequest("ProMonthly", "Manual"))).StatusCode);
        }

        var theirs = await other.PostAsJsonAsync("/api/billing/checkout", new StartCheckoutRequest("ProMonthly", "Manual"));

        Assert.Equal(HttpStatusCode.TooManyRequests, codes[3]);
        Assert.All(codes[..3], c => Assert.Equal(HttpStatusCode.OK, c));
        Assert.Equal(HttpStatusCode.OK, theirs.StatusCode);
    }

    [PostgresFact]
    public async Task A_database_that_was_not_migrated_is_not_ready()
    {
        var connection = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "lekhabook_empty_" + Guid.NewGuid().ToString("N")[..12] };
        await ExecuteAsync($"CREATE DATABASE {connection.Database}");
        try
        {
            await using var app = App(new() { ["ConnectionStrings:LekhaBook"] = connection.ConnectionString });
            using var behind = app.CreateClient();
            using var current = api.Factory.CreateClient();

            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await behind.GetAsync("/health/ready")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await current.GetAsync("/health/ready")).StatusCode);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecuteAsync($"DROP DATABASE IF EXISTS {connection.Database} WITH (FORCE)");
        }
    }

    // ---------------- Helpers ----------------

    private string ConnectionString =>
        api.Factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("LekhaBook")!;

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ConnectionString);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private WebApplicationFactory<Program> App(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:LekhaBook"] = ConnectionString,
            ["Database:MigrateOnStartup"] = "false",
            ["RateLimits:AuthPerMinute"] = "10000",
            ["Billing:EnforceLimits"] = "true",
        };
        foreach (var (key, value) in extra ?? [])
        {
            settings[key] = value;
        }

        return new WebApplicationFactory<Program>().WithTestSettings(settings);
    }

    private static HttpClient As(WebApplicationFactory<Program> app, ApiFixture.UserClient user)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = user.Http.DefaultRequestHeaders.Authorization;
        return client;
    }

    private async Task<HttpClient> ClientAsync(WebApplicationFactory<Program> app) => As(app, await api.NewUserAsync());

    private async Task<(HttpClient Client, string Token)> InviteAsync(WebApplicationFactory<Program> app, HttpClient owner, Guid company)
    {
        var user = await api.NewUserAsync();
        var response = await owner.PostAsJsonAsync($"/api/companies/{company}/invitations", new InviteRequest(user.Email, "Staff", "EntryPerson"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (As(app, user), (await response.Content.ReadFromJsonAsync<InviteResponse>())!.Token);
    }

    private static async Task BuyAsync(HttpClient client, string plan) =>
        (await client.PostAsJsonAsync("/api/billing/checkout", new StartCheckoutRequest(plan, "Manual"))).EnsureSuccessStatusCode();

    private static Task<HttpResponseMessage> CreateAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Pasal"));

    private static Task<HttpResponseMessage> MigrateAsync(HttpClient client, Guid companyId)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cash = new MigrateAccountDto(companyId, "Cash", "Cash", true, true, 0m, "Debit", today, null, null, null, null, null, null, null, null, false);
        return client.PostAsJsonAsync("/api/companies/migrate", new MigrateOfflineCompanyRequest(
            companyId, "Offline Pasal", null, null, null, "BS", 4, "NPR", "Asia/Kathmandu", [], [cash], []));
    }
}
