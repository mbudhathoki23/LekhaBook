using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>The API with plan limits on, and a way to make a plan older.</summary>
public sealed class BillingApiFixture : ApiFixture
{
    protected override void Configure(Dictionary<string, string?> settings) => settings["Billing:EnforceLimits"] = "true";

    /// <summary>As if the user's plan had ended that many days ago.</summary>
    public Task EndPlanAsync(HttpClient owner, int daysAgo) => SetAsync(owner, "CurrentPeriodEndUtc", daysAgo);

    /// <summary>As if the user's plan had stopped including staff that many days ago.</summary>
    public Task EndStaffAsync(HttpClient owner, int daysAgo) => SetAsync(owner, "StaffEndedAtUtc", daysAgo);

    private async Task SetAsync(HttpClient owner, string column, int daysAgo)
    {
        var me = (await owner.GetFromJsonAsync<MeResponse>("/api/me"))!;
        await using var db = new NpgsqlConnection(Factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("LekhaBook"));
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"""UPDATE "Subscriptions" SET "{column}" = now() - make_interval(days => {daysAgo}) WHERE "UserId" = '{me.UserId}'""", db);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
}

/// <summary>90 days after the plan covering a business ends, it can be read but not changed (D35).</summary>
public sealed class BillingReadOnlyTests(BillingApiFixture api) : IClassFixture<BillingApiFixture>
{
    private static DateOnly Today => CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);

    [PostgresFact]
    public async Task For_90_days_after_the_plan_ends_everything_still_works_and_the_date_is_given()
    {
        var (owner, company) = await api.NewCompanyAsync();
        await api.EndPlanAsync(owner.Http, daysAgo: 89);

        var added = await AddPartyAsync(owner.Http, company);

        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var summary = await SummaryAsync(owner.Http, company);
        Assert.InRange(summary.ReadOnlyFromUtc!.Value, DateTime.UtcNow, DateTime.UtcNow.AddDays(1.1));
        Assert.False(summary.IsReadOnly(DateTime.UtcNow));
    }

    [PostgresFact]
    public async Task After_90_days_the_business_can_be_read_but_not_changed_until_renewed()
    {
        var (owner, company) = await api.NewCompanyAsync();
        (await AddPartyAsync(owner.Http, company)).EnsureSuccessStatusCode();
        await api.EndPlanAsync(owner.Http, daysAgo: 91);
        var url = $"/api/companies/{company}";

        var add = await AddPartyAsync(owner.Http, company);
        var calendar = await owner.Http.PutAsJsonAsync($"{url}/calendar", new UpdateCalendarRequest("AD"));
        var push = await PushPartyAsync(owner.Http, company);
        var product = await owner.Http.PostAsJsonAsync($"{url}/products", new SaveProductRequest("Rice", Id: Guid.CreateVersion7()));
        var invoice = await owner.Http.PostAsJsonAsync($"{url}/invoices",
            new SaveInvoiceRequest(Guid.CreateVersion7(), "SalesInvoice", Today, Guid.NewGuid(), [], new(0, 0, 0, 0, 0, 0)));
        Assert.Equal(HttpStatusCode.PaymentRequired, product.StatusCode);
        Assert.Equal(HttpStatusCode.PaymentRequired, invoice.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.Http.GetAsync($"{url}/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.Http.GetAsync($"{url}/stock/summary")).StatusCode);

        // 402, never 403: a device wipes a business it is refused 403 on.
        Assert.Equal(HttpStatusCode.PaymentRequired, add.StatusCode);
        Assert.Contains("view-only", await add.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.PaymentRequired, calendar.StatusCode);
        Assert.False(push.Ok);
        Assert.Equal(BillingCatalog.ReadOnlyMessage, push.Error);
        Assert.Equal(HttpStatusCode.OK, (await owner.Http.GetAsync($"{url}/parties")).StatusCode);
        var party = (await owner.Http.GetFromJsonAsync<List<PartyDto>>($"{url}/parties"))![0];
        var shared = await owner.Http.PostAsJsonAsync(
            $"{url}/report-links", new CreateReportLinkRequest(party.Id));
        Assert.True(shared.IsSuccessStatusCode, await shared.Content.ReadAsStringAsync());
        Assert.NotEmpty((await owner.Http.GetFromJsonAsync<PullResponse>($"{url}/sync/pull"))!.Rows);
        var details = await owner.Http.GetFromJsonAsync<CompanyDetails>(url);
        var summary = await SummaryAsync(owner.Http, company);
        Assert.True(summary.IsReadOnly(DateTime.UtcNow));
        Assert.Equal(summary.ReadOnlyFromUtc, details!.ReadOnlyFromUtc);

        await BuyAsync(owner.Http, "ProMonthly");

        Assert.Equal(HttpStatusCode.Created, (await AddPartyAsync(owner.Http, company)).StatusCode);
        Assert.True((await PushPartyAsync(owner.Http, company)).Ok);
        Assert.Null((await SummaryAsync(owner.Http, company)).ReadOnlyFromUtc);
    }

    [PostgresFact]
    public async Task Staff_can_still_be_removed_from_a_view_only_business_and_strangers_learn_nothing()
    {
        var (owner, company) = await api.NewCompanyAsync();
        var staff = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(owner, company, staff, "EntryPerson");
        await api.EndPlanAsync(owner.Http, daysAgo: 91);
        var stranger = await api.NewUserAsync();

        var theirs = await AddPartyAsync(staff.Http, company);
        var outside = await AddPartyAsync(stranger.Http, company);
        var removed = await owner.Http.DeleteAsync($"/api/companies/{company}/members/{member.MemberId}");

        Assert.Equal(HttpStatusCode.PaymentRequired, theirs.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
    }

    [PostgresFact]
    public async Task Staff_left_after_a_move_to_Pro_become_view_only_after_90_days()
    {
        var (owner, company) = await api.NewCompanyAsync();
        var staff = await api.NewUserAsync();
        await ApiFixture.AddMemberAsync(owner, company, staff, "Partner");
        await BuyAsync(owner.Http, "ProMonthly");

        Assert.Equal(HttpStatusCode.Created, (await AddPartyAsync(staff.Http, company)).StatusCode);
        Assert.NotNull((await SummaryAsync(staff.Http, company)).ReadOnlyFromUtc);
        Assert.Null((await SummaryAsync(owner.Http, company)).ReadOnlyFromUtc);
        Assert.NotNull((await StatusAsync(owner.Http)).StaffReadOnlyFromUtc);

        await api.EndStaffAsync(owner.Http, daysAgo: 91);

        Assert.Equal(HttpStatusCode.PaymentRequired, (await AddPartyAsync(staff.Http, company)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await AddPartyAsync(owner.Http, company)).StatusCode);

        await BuyAsync(owner.Http, "BusinessMonthly");

        Assert.Equal(HttpStatusCode.Created, (await AddPartyAsync(staff.Http, company)).StatusCode);
        Assert.Null((await StatusAsync(owner.Http)).StaffReadOnlyFromUtc);
    }

    [PostgresFact]
    public async Task A_second_upload_of_offline_books_cannot_write_into_a_view_only_business()
    {
        var owner = await api.NewUserAsync();
        var company = Guid.CreateVersion7();
        var cash = new MigrateAccountDto(
            Guid.CreateVersion7(), "Cash", "Cash", true, true, 0m, "Debit", Today, null, null, null, null, null, null, null, null, false);
        var request = new MigrateOfflineCompanyRequest(
            company, "Offline Pasal", null, null, null, "BS", 4, "NPR", "Asia/Kathmandu", [], [cash], []);
        (await owner.Http.PostAsJsonAsync("/api/companies/migrate", request)).EnsureSuccessStatusCode();
        await api.EndPlanAsync(owner.Http, daysAgo: 91);

        var again = await owner.Http.PostAsJsonAsync("/api/companies/migrate", request);

        Assert.Equal(HttpStatusCode.PaymentRequired, again.StatusCode);
    }

    [PostgresFact]
    public async Task With_limits_off_nothing_becomes_view_only()
    {
        var (owner, company) = await api.NewCompanyAsync();
        await api.EndPlanAsync(owner.Http, daysAgo: 400);
        await using var open = api.Factory.WithTestSettings(new()
        {
            ["ConnectionStrings:LekhaBook"] = api.Factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("LekhaBook"),
            ["Database:MigrateOnStartup"] = "false",
            ["Billing:EnforceLimits"] = "false",
        });
        using var client = open.CreateClient();
        client.DefaultRequestHeaders.Authorization = owner.Http.DefaultRequestHeaders.Authorization;

        Assert.Equal(HttpStatusCode.Created, (await AddPartyAsync(client, company)).StatusCode);
        Assert.Null((await SummaryAsync(client, company)).ReadOnlyFromUtc);
    }

    // ---------------- Helpers ----------------

    private static Task<HttpResponseMessage> AddPartyAsync(HttpClient client, Guid company) =>
        client.PostAsJsonAsync($"/api/companies/{company}/parties",
            new SavePartyRequest("Party " + Guid.NewGuid().ToString("N")[..8], "Customer", Id: Guid.CreateVersion7()));

    private static async Task<PushItemResult> PushPartyAsync(HttpClient client, Guid company)
    {
        var party = new SavePartyRequest("Party " + Guid.NewGuid().ToString("N")[..8], "Customer", Id: Guid.CreateVersion7());
        var item = new PushItem("Party", "Create", JsonSerializer.Serialize(party, JsonSerializerOptions.Web), "1", 0);
        var response = await client.PostAsJsonAsync($"/api/companies/{company}/sync/push", new PushRequest([item]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.Single((await response.Content.ReadFromJsonAsync<PushResponse>())!.Results);
    }

    private static async Task<CompanySummary> SummaryAsync(HttpClient client, Guid company) =>
        (await client.GetFromJsonAsync<MeResponse>("/api/me"))!.Companies.Single(c => c.CompanyId == company);

    private static async Task<BillingStatusResponse> StatusAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<BillingStatusResponse>("/api/billing/status"))!;

    private static async Task BuyAsync(HttpClient client, string plan) =>
        (await client.PostAsJsonAsync("/api/billing/checkout", new StartCheckoutRequest(plan, "Manual"))).EnsureSuccessStatusCode();
}
