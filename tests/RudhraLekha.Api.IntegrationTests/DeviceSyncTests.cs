using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.Testing;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>
/// A phone (the real device store, data service and sync engine) against the real API: what is entered with no
/// connection reaches the server once and unchanged, and nothing the user did is silently lost.
/// </summary>
public sealed partial class DeviceSyncTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6];

    private static DateOnly Today => CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);

    [PostgresFact]
    public async Task A_full_page_that_does_not_advance_the_cursor_is_never_requested_twice()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        await using var db = phone.Databases.CreateDbContext();
        var start = (await db.SyncCheckpoints.AsNoTracking().SingleAsync()).LastPulledVersion;
        var calls = 0;
        var stale = new PulledRow(SyncEntityType.Account, phone.Cash, start, DateTime.UtcNow, null, null, false, "{}");
        phone.Cable.PullOverride = () => ++calls == 1
            ? new PullResponse(start, Enumerable.Repeat(stale, SyncProtocol.DefaultPullSize).ToArray())
            : new PullResponse(start, []);

        await phone.SyncAsync();

        Assert.Equal(1, calls);
        Assert.Equal(SyncState.Error, phone.Engine.State);
        Assert.Equal(start, (await db.SyncCheckpoints.AsNoTracking().SingleAsync()).LastPulledVersion);
        phone.Cable.PullOverride = null;
        await phone.SyncAsync();
        Assert.Equal(SyncState.Synced, phone.Engine.State);
    }

    [PostgresFact]
    public async Task Switching_companies_while_sending_a_change_downloads_the_selected_books_as_soon_as_it_finishes()
    {
        var (owner, first) = await api.NewCompanyAsync();
        using var response = await owner.Http.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Second"));
        var second = (await response.Content.ReadFromJsonAsync<CompanySummary>())!.CompanyId;
        await using var phone = await Phone.SignedInAsync(api, owner, first);
        phone.GoOffline();
        Assert.True((await phone.Data.AddPartyAsync(first, new("Hari", "Customer"))).Ok);
        await phone.WhilePushingAsync(async () =>
        {
            phone.GoOnline();
            await phone.Session.SelectCompanyAsync(second);
        });

        await phone.Engine.WaitUntilIdleAsync();
        Assert.Equal(second, phone.Session.CurrentCompany!.CompanyId);
        await using var db = phone.Databases.CreateDbContext();
        Assert.True(await db.SyncCheckpoints.AnyAsync(c => c.CompanyId == second && c.LastPulledVersion > 0));
        Assert.True(await db.Accounts.AnyAsync(a => a.CompanyId == second && a.Type == AccountType.Cash));
        Assert.False(await db.Outbox.AnyAsync());
    }

    [PostgresFact]
    public async Task A_retry_or_discard_is_limited_to_unresolved_issues_in_the_selected_company()
    {
        var (owner, first) = await api.NewCompanyAsync();
        using var response = await owner.Http.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Second"));
        var second = (await response.Content.ReadFromJsonAsync<CompanySummary>())!.CompanyId;
        await using var phone = await Phone.SignedInAsync(api, owner, first);
        phone.GoOffline();
        Assert.True((await phone.Data.AddPartyAsync(first, new("Hari", "Customer"))).Ok);
        await using var db = phone.Databases.CreateDbContext();
        var old = await db.Outbox.SingleAsync();
        old.LastError = "Refused";
        old.Attempts = 1;
        await db.SaveChangesAsync();

        await phone.Session.SelectCompanyAsync(second);
        Assert.Equal(second, phone.Session.CurrentCompany!.CompanyId);
        await phone.Engine.RetryIssueAsync(old.Id);
        await phone.Engine.DiscardIssueAsync(old.Id);
        Assert.Equal("Refused", (await db.Outbox.AsNoTracking().SingleAsync()).LastError);

        await phone.Session.SelectCompanyAsync(first);
        await phone.Engine.RetryIssueAsync(old.Id);
        await phone.Engine.DiscardIssueAsync(old.Id); // no longer an issue
        var pending = await db.Outbox.AsNoTracking().SingleAsync();
        Assert.Null(pending.LastError);
        Assert.Equal(0, pending.Attempts);
    }

    [PostgresFact]
    public async Task Revocation_removes_cached_parties_that_reference_a_category()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var staff = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(owner, companyId, staff, "Accountant");
        var root = $"/api/companies/{companyId}";
        var categoryId = Guid.CreateVersion7();
        (await owner.Http.PostAsJsonAsync($"{root}/party-categories",
            new SavePartyCategoryRequest("Wholesale", categoryId))).EnsureSuccessStatusCode();
        (await owner.Http.PostAsJsonAsync($"{root}/parties",
            new SavePartyRequest("Buyer", "Customer", CategoryId: categoryId))).EnsureSuccessStatusCode();
        await using var phone = await Phone.SignedInAsync(api, staff, companyId);
        var before = Assert.Single((await phone.Data.GetPartiesAsync(companyId)).Value!);
        Assert.Equal("Wholesale", before.CategoryName);

        (await owner.Http.DeleteAsync($"{root}/members/{member.MemberId}")).EnsureSuccessStatusCode();
        await phone.SyncAsync();

        Assert.Equal("Access to this company was revoked.", phone.Engine.LastError);
        await using var db = phone.Databases.CreateDbContext();
        Assert.False(await db.Companies.AnyAsync(c => c.Id == companyId));
        Assert.False(await db.Accounts.AnyAsync(a => a.CompanyId == companyId));
        Assert.False(await db.PartyCategories.AnyAsync(c => c.CompanyId == companyId));
        Assert.Equal(403, (await phone.Data.GetPartiesAsync(companyId)).StatusCode);
        Assert.DoesNotContain(phone.Session.Me!.Companies, c => c.CompanyId == companyId);
        Assert.Equal(403, (await phone.Data.GetPartyCategoriesAsync(companyId)).StatusCode);
        Assert.Equal(403, (await phone.Data.AddPartyAsync(companyId, new("After removal", "Customer"))).StatusCode);
    }

    [PostgresFact]
    public Task Revocation_cleans_up_the_receipt_bytes_owned_by_that_user() => CheckRevokedReceiptAsync(profileFirst: false);

    [PostgresFact]
    public Task Revocation_cleans_up_receipts_when_a_profile_refresh_happens_before_sync() => CheckRevokedReceiptAsync(profileFirst: true);

    private async Task CheckRevokedReceiptAsync(bool profileFirst)
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        owner.GoOffline();
        var entry = await owner.AddAsync("PaymentIn", 40m, owner.Party, owner.Cash);
        using var file = new MemoryStream(Jpeg);
        Assert.True((await owner.Files.UploadAttachmentAsync(owner.CompanyId, file, "bill.jpg", "image/jpeg", entry.Id)).Ok);
        await owner.SyncAsync();
        var staff = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(owner.User, owner.CompanyId, staff, "Accountant");
        await using var phone = await Phone.SignedInAsync(api, staff, owner.CompanyId);
        var receipt = Assert.Single((await phone.Files.GetAttachmentsAsync(owner.CompanyId, entry.Id)).Value!);
        Assert.True((await phone.Files.GetContentAsync(owner.CompanyId, receipt.Id)).Ok);
        Assert.Single(phone.ReceiptPaths);

        (await owner.Server.DeleteAsync($"/api/companies/{owner.CompanyId}/members/{member.MemberId}")).EnsureSuccessStatusCode();
        if (profileFirst)
        {
            await phone.Session.RefreshAsync();
            await phone.Engine.WaitUntilIdleAsync();
        }
        else
        {
            await phone.SyncAsync();
        }

        Assert.Empty(phone.ReceiptPaths);
        Assert.Equal(Jpeg, await File.ReadAllBytesAsync(Assert.Single(owner.ReceiptPaths)));
    }

    [PostgresFact]
    public async Task Offline_entries_show_at_once_and_upload_once_with_matching_balances()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        var (party, cash) = (phone.Party, phone.Cash);

        phone.GoOffline();
        var received = await phone.AddAsync("PaymentIn", 500m, party, cash);
        var mistake = await phone.AddAsync("PaymentIn", 75m, party, cash);
        Assert.True((await phone.Data.UpdateTransactionAsync(phone.CompanyId, received.Id, Change(650m, party, cash))).Ok);
        Assert.True((await phone.Data.DeleteTransactionAsync(phone.CompanyId, mistake.Id)).Ok);
        Assert.Equal(650m, await phone.CashBalanceAsync());
        Assert.Empty(await phone.ServerEntriesAsync());

        await phone.SyncAsync();
        await phone.SyncAsync(); // nothing is sent twice

        Assert.Empty(await phone.Engine.GetIssuesAsync());
        var entry = Assert.Single(await phone.ServerEntriesAsync());
        Assert.Equal((received.Id, 650m), (entry.Id, entry.Amount));
        Assert.Equal(650m, (await phone.ServerGetAsync<MoneyAccountDto>($"accounts/{cash}")).Balance);
        Assert.Equal(650m, await phone.CashBalanceAsync());
    }

    [PostgresFact]
    public async Task Reconnecting_pushes_a_locally_saved_entry_without_manual_sync()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();

        var entry = await phone.AddAsync("PaymentIn", 275m, phone.Party, phone.Cash);
        Assert.Equal(275m, await phone.CashBalanceAsync());
        Assert.Empty(await phone.ServerEntriesAsync());

        await phone.ReconnectAsync();

        Assert.Equal(entry.Id, Assert.Single(await phone.ServerEntriesAsync()).Id);
        Assert.Equal(275m, (await phone.ServerGetAsync<MoneyAccountDto>($"accounts/{phone.Cash}")).Balance);
    }

    [PostgresFact]
    public async Task An_edit_made_while_the_entry_is_uploading_is_not_lost()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 100m, phone.Party, phone.Cash);

        await phone.WhilePushingAsync(async () =>
            Assert.True((await phone.Data.UpdateTransactionAsync(phone.CompanyId, entry.Id, Change(222m, phone.Party, phone.Cash))).Ok));
        await phone.SyncAsync();

        Assert.Equal(222m, Assert.Single(await phone.ServerEntriesAsync()).Amount);
        Assert.Equal(222m, await phone.CashBalanceAsync());
        Assert.Empty(await phone.Engine.GetIssuesAsync());
    }

    [PostgresFact]
    public async Task A_void_made_while_the_entry_is_uploading_voids_it_on_the_server()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 100m, phone.Party, phone.Cash);

        await phone.WhilePushingAsync(async () =>
            Assert.True((await phone.Data.DeleteTransactionAsync(phone.CompanyId, entry.Id)).Ok));
        await phone.SyncAsync();

        Assert.Empty(await phone.ServerEntriesAsync());
        Assert.Equal(0m, await phone.CashBalanceAsync());
        Assert.Empty(await phone.Engine.GetIssuesAsync());
    }

    [PostgresFact]
    public async Task A_conflicting_change_stays_visible_until_discarded_then_the_server_copy_returns()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 100m, phone.Party, phone.Cash);
        await phone.SyncAsync();

        phone.GoOffline();
        Assert.True((await phone.Data.UpdateTransactionAsync(phone.CompanyId, entry.Id, Change(200m, phone.Party, phone.Cash))).Ok);
        (await phone.Server.PutAsJsonAsync($"/api/companies/{phone.CompanyId}/transactions/{entry.Id}",
            Change(300m, phone.Party, phone.Cash))).EnsureSuccessStatusCode();
        await phone.SyncAsync();

        var issue = Assert.Single(await phone.Engine.GetIssuesAsync());
        Assert.StartsWith("Conflict", issue.Error);
        Assert.Equal(200m, await phone.CashBalanceAsync()); // what the user entered, not silently replaced
        Assert.Equal(300m, Assert.Single(await phone.ServerEntriesAsync()).Amount);

        await phone.Engine.DiscardIssueAsync(issue.Id);

        Assert.Empty(await phone.Engine.GetIssuesAsync());
        Assert.Equal(300m, await phone.CashBalanceAsync());
    }

    [PostgresFact]
    public async Task Discarding_a_refused_new_entry_removes_it_from_the_phone()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        await phone.AddAsync("PaymentIn", 90m, phone.Party, phone.Cash);
        // The party is deleted on the server before the phone gets back.
        (await phone.Server.DeleteAsync($"/api/companies/{phone.CompanyId}/parties/{phone.Party}")).EnsureSuccessStatusCode();
        await phone.SyncAsync();
        var issue = Assert.Single(await phone.Engine.GetIssuesAsync());

        await phone.Engine.DiscardIssueAsync(issue.Id);

        Assert.Empty(await phone.Engine.GetIssuesAsync());
        Assert.Empty((await phone.Data.GetTransactionsAsync(phone.CompanyId)).Value!);
        Assert.Equal(0m, await phone.CashBalanceAsync());
    }

    private static UpdateTransactionRequest Change(decimal amount, Guid from, Guid to) =>
        new(Today, amount, from, to, null, null, null, CheckForDuplicates: false);
}
