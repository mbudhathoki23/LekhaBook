using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Pause one request before a write so another client can commit in that gap.</summary>
public sealed class ConcurrentBookWritesTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    [PostgresFact]
    public async Task Two_first_uploads_of_the_same_company_return_the_same_company()
    {
        var owner = await api.NewUserAsync();
        var books = Snapshot(OfflineParty("Original"));
        using var result = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync("/api/companies/migrate", books),
            () => owner.Http.PostAsJsonAsync("/api/companies/migrate", books),
            insertCompany: true);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var retry = (await result.Content.ReadFromJsonAsync<MigrateOfflineCompanyResponse>())!;
        Assert.True(retry.AlreadyExisted);
        Assert.Equal(books.CompanyId, retry.Company.CompanyId);
        Assert.Single((await owner.Http.GetFromJsonAsync<List<PartyDto>>($"/api/companies/{books.CompanyId}/parties"))!);
    }

    [PostgresFact]
    public async Task A_concurrent_migration_cannot_claim_another_companys_record_id()
    {
        var owner = await api.NewUserAsync();
        var other = await api.NewUserAsync();
        var books = Snapshot(OfflineParty("Pending"));
        var taken = books with { CompanyId = Guid.CreateVersion7() };
        using var result = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync("/api/companies/migrate", books),
            () => other.Http.PostAsJsonAsync("/api/companies/migrate", taken),
            insertCompany: true);

        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        await using var scope = api.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
        Assert.False(await db.Companies.AnyAsync(c => c.Id == books.CompanyId));
        Assert.True(await db.Companies.AnyAsync(c => c.Id == taken.CompanyId));
    }

    [PostgresFact]
    public async Task An_upgrade_retry_keeps_an_online_edit_committed_while_it_waited()
    {
        var owner = await api.NewUserAsync();
        var party = OfflineParty("Original");
        var books = Snapshot(party);
        using var initial = await owner.Http.PostAsJsonAsync("/api/companies/migrate", books);
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);

        var path = $"/api/companies/{books.CompanyId}/parties/{party.Id}";
        var retry = books with { Accounts = [party with { Name = "Offline" }] };
        using var merged = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync("/api/companies/migrate", retry),
            () => owner.Http.PutAsJsonAsync(path, new SavePartyRequest("Edited online", "Customer")));

        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);
        Assert.Equal("Edited online", (await owner.Http.GetFromJsonAsync<PartyDto>(path))!.Name);
    }

    [PostgresFact]
    public async Task Two_upgrade_retries_adding_the_same_record_only_add_it_once()
    {
        var owner = await api.NewUserAsync();
        var books = Snapshot(OfflineParty("Original"));
        using var initial = await owner.Http.PostAsJsonAsync("/api/companies/migrate", books);
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);
        var retry = books with { Accounts = [.. books.Accounts, OfflineParty("New")] };

        using var merged = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync("/api/companies/migrate", retry),
            () => owner.Http.PostAsJsonAsync("/api/companies/migrate", retry));

        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);
        var parties = await owner.Http.GetFromJsonAsync<List<PartyDto>>($"/api/companies/{books.CompanyId}/parties");
        Assert.Equal(2, parties!.Count);
        Assert.Single(parties, p => p.Name == "New");
    }

    [PostgresFact]
    public async Task An_upgrade_reserves_exactly_one_version_per_change_and_none_for_a_replay()
    {
        var owner = await api.NewUserAsync();
        var party = OfflineParty("Original");
        var books = Snapshot(party);
        using var initial = await owner.Http.PostAsJsonAsync("/api/companies/migrate", books);
        initial.EnsureSuccessStatusCode();

        await using var scope = api.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
        Task<long> LastVersionAsync() => db.CompanySyncStates.Where(s => s.CompanyId == books.CompanyId)
            .Select(s => s.LastVersion).SingleAsync();
        var before = await LastVersionAsync();
        var retry = books with { Accounts = [party with { Name = "Updated" }, OfflineParty("New"), OfflineParty("Another")] };
        for (var i = 0; i < 2; i++)
        {
            using var response = await owner.Http.PostAsJsonAsync("/api/companies/migrate", retry);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(before + 3, await LastVersionAsync());
        }

        var versions = await db.Accounts.Where(a => a.CompanyId == books.CompanyId && a.Version > before)
            .OrderBy(a => a.Version).Select(a => a.Version).ToListAsync();
        Assert.Equal([before + 1, before + 2, before + 3], versions);
        Assert.Equal(2, await db.AuditLogs.CountAsync(a => a.CompanyId == books.CompanyId && a.Action == "MigrateOffline"));
    }

    private static MigrateAccountDto OfflineParty(string name) =>
        new(Guid.CreateVersion7(), name, "Party", false, true, 0, "Debit", null,
            "Customer", null, null, null, null, null, null, null);

    private static MigrateOfflineCompanyRequest Snapshot(MigrateAccountDto party) =>
        new(Guid.CreateVersion7(), "Shop", null, null, null, "AD", 4, "NPR", "Asia/Kathmandu", [], [party], []);

    [PostgresFact]
    public async Task A_receipt_cannot_be_attached_to_an_entry_voided_while_it_waits()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var url = $"/api/companies/{companyId}";
        var (_, payment) = await PreparePaymentAsync(owner.Http, url);
        using var created = await owner.Http.PostAsJsonAsync($"{url}/transactions", payment);
        var entry = (await created.Content.ReadFromJsonAsync<TransactionDto>())!;
        using var form = TransactionTests.PhotoContent(entry.Id);

        using var upload = await InterleaveAsync(owner.Http,
            first => first.PostAsync($"{url}/attachments", form),
            () => owner.Http.DeleteAsync($"{url}/transactions/{entry.Id}"));

        Assert.Equal(HttpStatusCode.BadRequest, upload.StatusCode);
        await using var scope = api.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
        Assert.False(await db.Attachments.AnyAsync(a => a.TransactionId == entry.Id));
    }

    [PostgresFact]
    public async Task A_party_cannot_be_deleted_after_a_payment_uses_it()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var url = $"/api/companies/{companyId}";
        var (party, payment) = await PreparePaymentAsync(owner.Http, url);

        using var deletion = await InterleaveAsync(owner.Http,
            first => first.DeleteAsync($"{url}/parties/{party}"),
            () => owner.Http.PostAsJsonAsync($"{url}/transactions", payment));

        Assert.Equal(HttpStatusCode.Conflict, deletion.StatusCode);
        Assert.NotNull(await owner.Http.GetFromJsonAsync<PartyDto>($"{url}/parties/{party}"));
    }

    [PostgresFact]
    public async Task A_payment_cannot_post_to_a_party_deleted_while_it_waits()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var url = $"/api/companies/{companyId}";
        var (party, payment) = await PreparePaymentAsync(owner.Http, url);

        using var created = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync($"{url}/transactions", payment),
            () => owner.Http.DeleteAsync($"{url}/parties/{party}"));

        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.Empty((await owner.Http.GetFromJsonAsync<List<TransactionDto>>($"{url}/transactions"))!);
    }

    [PostgresFact]
    public async Task A_retried_party_create_that_waited_for_the_same_id_replays_the_existing_party()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var path = $"/api/companies/{companyId}/parties";
        var party = new SavePartyRequest("Hari", "Customer", Id: Guid.CreateVersion7());

        using var retry = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync(path, party),
            () => owner.Http.PostAsJsonAsync(path, party));

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(party.Id, Assert.Single((await owner.Http.GetFromJsonAsync<List<PartyDto>>(path))!).Id);
    }

    [PostgresFact]
    public async Task A_second_category_with_the_same_name_is_rejected_even_after_waiting()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var path = $"/api/companies/{companyId}/categories";

        using var duplicate = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync(path, new SaveCategoryRequest("Freight", "Expense", Guid.CreateVersion7())),
            () => owner.Http.PostAsJsonAsync(path, new SaveCategoryRequest("FREIGHT", "Expense", Guid.CreateVersion7())));

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var categories = await owner.Http.GetFromJsonAsync<List<CategoryDto>>(path);
        Assert.Single(categories!, c => c.Name.Equals("Freight", StringComparison.OrdinalIgnoreCase));
    }

    [PostgresFact]
    public Task A_party_opening_balance_is_checked_at_the_point_of_commit() =>
        ConflictingOpeningAsync(isParty: true);

    [PostgresFact]
    public Task A_bank_opening_balance_is_checked_at_the_point_of_commit() =>
        ConflictingOpeningAsync(isParty: false);

    private async Task ConflictingOpeningAsync(bool isParty)
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var url = $"/api/companies/{companyId}";
        var id = Guid.CreateVersion7();
        var party = new SavePartyRequest("Customer", "Customer", Id: id);
        var bank = new SaveMoneyAccountRequest("Bank", "Bank", Id: id);
        var type = isParty ? "Party" : "MoneyAccount";

        PushRequest Push(string operation, object payload, long version = 0) => new(
            [new PushItem(type, operation, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), Guid.NewGuid().ToString("N"), version)]);

        using var created = await owner.Http.PostAsJsonAsync($"{url}/sync/push", Push("Create", isParty ? party : bank));
        var original = Assert.Single((await created.Content.ReadFromJsonAsync<PushResponse>())!.Results);
        Assert.True(original.Ok, original.Error);
        var update = Push("Update", isParty
            ? new SyncPartyUpdatePayload(id, party with { OpeningBalance = 100 })
            : new SyncMoneyAccountUpdatePayload(id, bank with { OpeningBalance = 100 }), original.Version!.Value);

        using var stale = await InterleaveAsync(owner.Http,
            first => first.PostAsJsonAsync($"{url}/sync/push", update),
            () => isParty
                ? owner.Http.PutAsJsonAsync($"{url}/parties/{id}", party with { OpeningBalance = 200 })
                : owner.Http.PutAsJsonAsync($"{url}/accounts/{id}", bank with { OpeningBalance = 200 }));

        var result = Assert.Single((await stale.Content.ReadFromJsonAsync<PushResponse>())!.Results);
        Assert.False(result.Ok);
        Assert.StartsWith("Conflict", result.Error);
        var amount = isParty
            ? (await owner.Http.GetFromJsonAsync<PartyDto>($"{url}/parties/{id}"))!.OpeningBalance
            : (await owner.Http.GetFromJsonAsync<MoneyAccountDto>($"{url}/accounts/{id}"))!.OpeningBalance;
        Assert.Equal(200, amount);
    }

    private static async Task<(Guid Party, CreateTransactionRequest Payment)> PreparePaymentAsync(HttpClient client, string url)
    {
        var cash = (await client.GetFromJsonAsync<List<MoneyAccountDto>>($"{url}/accounts"))!.First(a => a.Type == "Cash");
        var id = Guid.CreateVersion7();
        using var response = await client.PostAsJsonAsync($"{url}/parties", new SavePartyRequest("Hari", "Customer", Id: id));
        response.EnsureSuccessStatusCode();
        return (id, new CreateTransactionRequest("PaymentIn", null, 50, id, cash.Id));
    }

    private async Task<HttpResponseMessage> InterleaveAsync(
        HttpClient owner, Func<HttpClient, Task<HttpResponseMessage>> delayed, Func<Task<HttpResponseMessage>> intervening,
        bool insertCompany = false)
    {
        var barrier = new BeforeWrite(insertCompany);
        await using var app = api.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<PostgresDbContext>(options => options.AddInterceptors(barrier))));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;
        var pending = delayed(client);
        try
        {
            await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            using var result = await intervening();
            result.EnsureSuccessStatusCode();
        }
        finally
        {
            barrier.Resume.TrySetResult();
        }

        return await pending;
    }

    private sealed class BeforeWrite(bool insertCompany) : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
            PauseAsync(command, result, ct);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default) =>
            PauseAsync(command, result, ct);

        private async ValueTask<InterceptionResult<T>> PauseAsync<T>(DbCommand command, InterceptionResult<T> result, CancellationToken ct)
        {
            var statement = insertCompany ? "INSERT INTO \"Companies\"" : "UPDATE \"CompanySyncStates\"";
            if (command.CommandText.Contains(statement, StringComparison.Ordinal))
            {
                Reached.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }

            return result;
        }
    }
}
