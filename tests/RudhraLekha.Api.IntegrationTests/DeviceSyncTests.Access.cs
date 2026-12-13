using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.Testing;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Api.IntegrationTests;

public sealed partial class DeviceSyncTests
{
    [PostgresFact]
    public async Task Offline_the_phone_applies_the_users_permissions()
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        owner.GoOffline();
        var theirs = await owner.AddAsync("PaymentIn", 40m, owner.Party, owner.Cash);
        await owner.SyncAsync();

        var staff = await api.NewUserAsync("staff" + Guid.NewGuid().ToString("N")[..6]);
        await ApiFixture.AddMemberAsync(owner.User, owner.CompanyId, staff, "EntryPerson",
            [Permission.CustomersView, Permission.PaymentInView, Permission.PaymentInCreate]);
        await using var phone = await Phone.SignedInAsync(api, staff, owner.CompanyId);
        phone.GoOffline();

        var edit = await phone.Data.UpdateTransactionAsync(owner.CompanyId, theirs.Id, Change(1m, owner.Party, owner.Cash));
        Assert.Equal(403, edit.StatusCode);
        Assert.Equal(403, (await phone.Data.DeleteTransactionAsync(owner.CompanyId, theirs.Id)).StatusCode);
        Assert.Equal(403, (await phone.Data.GetMoneyAccountsAsync(owner.CompanyId)).StatusCode);
        Assert.Equal(403, (await phone.Data.DeletePartyAsync(owner.CompanyId, owner.Party)).StatusCode);
        using (var photo = new MemoryStream(Jpeg))
        {
            var attach = await phone.Files.UploadAttachmentAsync(owner.CompanyId, photo, "bill.jpg", "image/jpeg", theirs.Id);
            Assert.Equal(403, attach.StatusCode);
        }

        await phone.Engine.SyncNowAsync();
        Assert.Equal(0, phone.Engine.PendingCount);
    }

    [PostgresFact]
    public async Task Offline_reads_use_permissions_of_the_requested_company_after_switching()
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        owner.GoOffline();
        var entry = await owner.AddAsync("PaymentIn", 35m, owner.Party, owner.Cash);
        await owner.SyncAsync();
        var (staff, ownCompany) = await api.NewCompanyAsync();
        await ApiFixture.AddMemberAsync(owner.User, owner.CompanyId, staff, "EntryPerson", [Permission.SuppliersView]);
        await using var phone = await Phone.SignedInAsync(api, staff, owner.CompanyId);
        phone.GoOffline();
        Assert.Equal(403, (await phone.Data.GetTransactionAsync(owner.CompanyId, entry.Id)).StatusCode);

        await phone.Session.SelectCompanyAsync(ownCompany);
        Assert.Equal(ownCompany, phone.Session.CurrentCompany!.CompanyId);
        Assert.Empty((await phone.Data.GetPartiesAsync(owner.CompanyId)).Value!);
        Assert.Equal(403, (await phone.Data.GetPartyAsync(owner.CompanyId, owner.Party)).StatusCode);
        Assert.Empty((await phone.Data.GetTransactionsAsync(owner.CompanyId)).Value!);
        Assert.Equal(403, (await phone.Data.GetTransactionAsync(owner.CompanyId, entry.Id)).StatusCode);
    }

    [PostgresFact]
    public async Task Cached_receipts_follow_the_latest_entry_permission_even_offline()
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        owner.GoOffline();
        var entry = await owner.AddAsync("PaymentIn", 40m, owner.Party, owner.Cash);
        using var file = new MemoryStream(Jpeg);
        Assert.True((await owner.Files.UploadAttachmentAsync(owner.CompanyId, file, "bill.jpg", "image/jpeg", entry.Id)).Ok);
        await owner.SyncAsync();
        var staff = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(owner.User, owner.CompanyId, staff, "EntryPerson",
            [Permission.CustomersView, Permission.PaymentInView]);
        await using var phone = await Phone.SignedInAsync(api, staff, owner.CompanyId);
        var receipt = Assert.Single((await phone.Files.GetAttachmentsAsync(owner.CompanyId, entry.Id)).Value!);
        using var services = new ServiceCollection()
            .AddSingleton(phone.Session)
            .AddSingleton<IAttachmentService>(phone.Files)
            .AddScoped<AttachmentContentCache>()
            .BuildServiceProvider();
        var cache = services.GetRequiredService<AttachmentContentCache>();
        Assert.True((await cache.GetAsync(owner.CompanyId, receipt.Id)).Ok);

        (await owner.Server.PutAsJsonAsync($"/api/companies/{owner.CompanyId}/members/{member.MemberId}",
            new UpdateMemberRequest("EntryPerson", [Permission.CustomersView]))).EnsureSuccessStatusCode();
        await phone.Session.RefreshAsync();
        await phone.Engine.WaitUntilIdleAsync();
        phone.GoOffline();

        Assert.Equal(403, (await phone.Data.GetTransactionAsync(owner.CompanyId, entry.Id)).StatusCode);
        Assert.Equal(403, (await phone.Files.GetContentAsync(owner.CompanyId, receipt.Id)).StatusCode);
        Assert.Equal(403, (await cache.GetAsync(owner.CompanyId, receipt.Id)).StatusCode);
        Assert.Equal(403, (await phone.Files.GetAttachmentsAsync(owner.CompanyId, entry.Id)).StatusCode);
        Assert.Empty((await phone.Files.GetAttachmentsAsync(owner.CompanyId)).Value!);
    }

    [PostgresFact]
    public async Task An_obsolete_file_index_cannot_upload_another_companys_receipt()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var entry = await phone.AddAsync("PaymentIn", 40m, phone.Party, phone.Cash);
        using var file = new MemoryStream(Jpeg);
        Assert.True((await phone.Files.UploadAttachmentAsync(phone.CompanyId, file, "bill.jpg", "image/jpeg", entry.Id)).Ok);

        var wrongFolder = Directory.CreateDirectory(Path.Combine(phone.Databases.DirectoryPath, "files", Guid.CreateVersion7().ToString("N")));
        var wrongPath = Path.Combine(wrongFolder.FullName, "bill.jpg");
        await File.WriteAllBytesAsync(wrongPath, Jpeg);
        await using var db = phone.Databases.CreateDbContext();
        await db.LocalAttachmentFiles.ExecuteUpdateAsync(u => u.SetProperty(f => f.LocalPath, wrongPath));

        await phone.SyncAsync();

        Assert.Empty(await phone.ServerGetAsync<List<AttachmentDto>>($"attachments?transactionId={entry.Id}"));
        Assert.Equal(1, phone.Engine.PendingCount);
        Assert.True(File.Exists(wrongPath));
    }

    [PostgresFact]
    public async Task An_adjustment_requires_the_accounts_view_permission_on_both_device_and_server()
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        var staff = await api.NewUserAsync();
        await ApiFixture.AddMemberAsync(owner.User, owner.CompanyId, staff, "EntryPerson",
            [Permission.PartyAdjustmentsManage, Permission.AccountsAdjust]);
        await using var phone = await Phone.SignedInAsync(api, staff, owner.CompanyId);
        phone.GoOffline();

        foreach (var account in new[] { owner.Party, owner.Cash })
        {
            var request = new AdjustBalanceRequest(true, 10m, Guid.CreateVersion7());
            var response = await staff.Http.PostAsJsonAsync(
                $"/api/companies/{owner.CompanyId}/accounts/{account}/adjustments", request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(403, (await phone.Extras.AdjustBalanceAsync(owner.CompanyId, account, request)).StatusCode);
        }

        Assert.Equal(0, phone.Engine.PendingCount);
    }

    [PostgresFact]
    public async Task Full_backup_requires_export_and_visibility_of_every_kind_of_record()
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        var staff = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(owner.User, owner.CompanyId, staff, "EntryPerson",
            [Permission.SuppliersView, Permission.ReportsExport]);
        await using var phone = await Phone.SignedInAsync(api, staff, owner.CompanyId);
        Assert.True(owner.Backup.IsAvailable);
        Assert.True((await owner.Backup.ExportCompanyJsonAsync(owner.CompanyId)).Ok);
        Assert.Equal(403, (await phone.Backup.ExportCompanyJsonAsync(owner.CompanyId)).StatusCode);
        Assert.False(phone.Backup.IsAvailable);

        var allExceptExport = Permission.AllGrants.Except([Permission.ReportsExport]).ToList();
        (await owner.Server.PutAsJsonAsync($"/api/companies/{owner.CompanyId}/members/{member.MemberId}",
            new UpdateMemberRequest("Accountant", allExceptExport))).EnsureSuccessStatusCode();
        await phone.Session.RefreshAsync();
        await phone.Engine.WaitUntilIdleAsync();
        Assert.Equal(403, (await phone.Backup.ExportCompanyJsonAsync(owner.CompanyId)).StatusCode);
        Assert.False(phone.Backup.IsAvailable);
    }

    [PostgresFact]
    public async Task A_forbidden_company_response_never_falls_back_to_cached_details()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var staff = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(owner, companyId, staff, "Accountant");
        await using var phone = await Phone.SignedInAsync(api, staff, companyId);
        phone.GoOffline();
        Assert.True((await phone.Companies.GetCompanyAsync(companyId)).Ok);

        (await owner.Http.DeleteAsync($"/api/companies/{companyId}/members/{member.MemberId}")).EnsureSuccessStatusCode();
        phone.GoOnline();
        Assert.Equal(403, (await phone.Companies.GetCompanyAsync(companyId)).StatusCode);

        phone.GoOffline();
        Assert.Equal(403, (await phone.Companies.GetCompanyAsync(companyId)).StatusCode);
        Assert.Null(phone.Session.CurrentCompany);
        Assert.Equal(403, (await phone.Data.GetMoneyAccountsAsync(companyId)).StatusCode);
        await using var db = phone.Databases.CreateDbContext();
        Assert.False(await db.Companies.AnyAsync(c => c.Id == companyId));
        Assert.False(await db.Accounts.AnyAsync(c => c.CompanyId == companyId));
    }

    [PostgresFact]
    public async Task Company_settings_and_logo_cache_follow_an_online_change_and_a_removal_from_another_device()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        var company = phone.CompanyId;
        using var logo = new MemoryStream(Jpeg);
        Assert.True((await phone.Companies.UploadLogoAsync(company, logo, "logo.jpg", "image/jpeg")).Ok);
        Assert.True((await phone.Companies.UpdateCalendarAsync(company, "AD")).Ok);
        phone.GoOffline();

        var cached = (await phone.Companies.GetCompanyAsync(company)).Value!;
        Assert.Equal("AD", cached.Calendar);
        Assert.True(cached.HasLogo);
        Assert.Equal(Jpeg, (await phone.Companies.GetLogoAsync(company)).Value!.Content);

        (await phone.Server.DeleteAsync($"/api/companies/{company}/logo")).EnsureSuccessStatusCode();
        await phone.SyncAsync();
        phone.GoOffline();

        Assert.False((await phone.Companies.GetCompanyAsync(company)).Value!.HasLogo);
        Assert.Equal(404, (await phone.Companies.GetLogoAsync(company)).StatusCode);
    }

    [PostgresFact]
    public async Task A_logo_loaded_on_one_device_is_replaced_online_and_cached_for_offline_use_on_another()
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        var company = owner.CompanyId;
        using var first = new MemoryStream(Jpeg);
        Assert.True((await owner.Companies.UploadLogoAsync(company, first, "first.jpg", "image/jpeg")).Ok);
        await using var other = await Phone.SignedInAsync(api, owner.User, company);
        Assert.Equal(Jpeg, (await other.Companies.GetLogoAsync(company)).Value!.Content);

        byte[] updated = [.. Jpeg, 7, 8];
        using var second = new MemoryStream(updated);
        Assert.True((await owner.Companies.UploadLogoAsync(company, second, "second.jpg", "image/jpeg")).Ok);
        Assert.Equal(updated, (await other.Companies.GetLogoAsync(company)).Value!.Content);
        other.GoOffline();
        Assert.Equal(updated, (await other.Companies.GetLogoAsync(company)).Value!.Content);

        Assert.True((await owner.Companies.DeleteLogoAsync(company)).Ok);
        owner.GoOffline();
        Assert.Equal(404, (await owner.Companies.GetLogoAsync(company)).StatusCode);
    }

    [PostgresFact]
    public async Task A_view_only_business_keeps_queued_entries_until_the_plan_is_renewed()
    {
        var billed = new BillingApiFixture();
        await billed.InitializeAsync();
        try
        {
            await using var phone = await Phone.ForNewCompanyAsync(billed);
            phone.GoOffline();
            await phone.AddAsync("PaymentIn", 40m, phone.Party, phone.Cash); // while it was still allowed
            await billed.EndPlanAsync(phone.Server, daysAgo: 91);

            await phone.SyncAsync();

            Assert.Equal(BillingCatalog.ReadOnlyMessage, Assert.Single(await phone.Engine.GetIssuesAsync()).Error);
            Assert.Null(phone.Engine.LastError); // the sync itself ran to the end, download included
            Assert.Equal(40m, await phone.CashBalanceAsync());
            Assert.False(phone.Session.Can(Permission.PaymentInCreate));
            Assert.True(phone.Session.Can(Permission.PaymentInView));
            phone.GoOffline();
            var refused = await phone.Data.AddTransactionAsync(phone.CompanyId,
                new CreateTransactionRequest("PaymentIn", Today, 5m, phone.Party, phone.Cash, Id: Guid.CreateVersion7(), CheckForDuplicates: false));
            Assert.Equal(BillingCatalog.ReadOnlyMessage, refused.Error);
            Assert.True((await phone.Data.GetTransactionsAsync(phone.CompanyId)).Ok);

            (await phone.Server.PostAsJsonAsync("/api/billing/checkout", new StartCheckoutRequest("ProMonthly", "Manual")))
                .EnsureSuccessStatusCode();
            await phone.SyncAsync();

            Assert.Empty(await phone.Engine.GetIssuesAsync());
            Assert.Equal(40m, Assert.Single(await phone.ServerEntriesAsync()).Amount);
            Assert.True(phone.Session.Can(Permission.PaymentInCreate));
        }
        finally
        {
            await billed.DisposeAsync();
        }
    }
}
