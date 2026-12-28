using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RudhraLekha.Client;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.Offline;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

public sealed partial class DeviceSyncTests
{
    [PostgresFact]
    public async Task Retrying_an_online_upgrade_brings_over_what_was_added_since()
    {
        var owner = await api.NewUserAsync("upgrader" + Guid.NewGuid().ToString("N")[..6]);
        var companyId = Guid.CreateVersion7();
        var (cash, party, adjust) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        MigrateAccountDto[] accounts =
        [
            new(cash, "Cash", "Cash", true, true, 0m, "Debit", Today, null, null, null, null, null, null, null, null, false),
            new(party, "Ram", "Party", false, true, 0m, "Debit", Today, "Customer", null, null, null, null, null, null, null, false),
            new(adjust, "Adjustment", "System", true, true, 0m, "Debit", Today, null, null, null, null, null, null, null, null, false),
        ];
        MigrateTransactionDto Entry(Guid id, decimal amount) =>
            new(id, "PaymentIn", id.ToString(), false, true, Today, amount, party, cash, null, null, null, "Posted", false);
        async Task<MigrateOfflineCompanyResponse> MigrateAsync(params MigrateTransactionDto[] entries)
        {
            var response = await owner.Http.PostAsJsonAsync("/api/companies/migrate", new MigrateOfflineCompanyRequest(
                companyId, "Upgrade Pasal", null, null, null, "BS", 4, "NPR", "Asia/Kathmandu", [], accounts, entries));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<MigrateOfflineCompanyResponse>())!;
        }

        await MigrateAsync(Entry(first, 10m));
        var again = await MigrateAsync(Entry(first, 15m), Entry(second, 20m));
        async Task<decimal> AmountAsync(Guid id) =>
            (await owner.Http.GetFromJsonAsync<List<TransactionDto>>($"/api/companies/{companyId}/transactions"))!
                .Single(t => t.Id == id).Amount;

        Assert.True(again.AlreadyExisted);
        Assert.Equal(2, again.TransactionsMigrated);
        Assert.Equal(15m, await AmountAsync(first));
        Assert.Equal(20m, await AmountAsync(second));

        // Once somebody has changed an entry online, an older device copy no longer replaces it.
        (await owner.Http.PutAsJsonAsync($"/api/companies/{companyId}/transactions/{first}",
            Change(99m, party, cash))).EnsureSuccessStatusCode();
        var third = await MigrateAsync(Entry(first, 15m), Entry(second, 20m));

        Assert.Equal(2, third.TransactionsMigrated);
        Assert.Equal(99m, await AmountAsync(first));
    }

    [PostgresFact]
    public async Task Retrying_an_upgrade_leaves_a_document_voided_online_alone()
    {
        var owner = await api.NewUserAsync("upgrader" + Guid.NewGuid().ToString("N")[..6]);
        var (companyId, cash, party, sales, vat, adjust) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(),
            Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        MigrateAccountDto Account(Guid id, string name, string type, BookRole? role = null, string? partyType = null) =>
            new(id, name, type, partyType is null, true, 0m, "Debit", Today, partyType, null, null, null, null, null, null, null, false, role?.ToString());
        MigrateAccountDto[] accounts = [Account(cash, "Cash", "Cash"), Account(party, "Ram", "Party", partyType: "Customer"),
            Account(sales, "Sales", "Income", BookRole.Sales), Account(vat, "VAT", "Tax", BookRole.Vat), Account(adjust, "Adjustment", "System")];
        async Task MigrateAsync(SaveInvoiceRequest sale, params (TransactionType Type, Guid From, decimal Amount)[] entries)
        {
            var response = await owner.Http.PostAsJsonAsync("/api/companies/migrate", new MigrateOfflineCompanyRequest(
                companyId, "Upgrade Pasal", null, null, "600000001", "BS", 4, "NPR", "Asia/Kathmandu", [], accounts,
                entries.Select(e => new MigrateTransactionDto(InvoiceRules.EntryId(sale.Id, e.Type), e.Type.ToString(), "INV-1", false, true, Today,
                    e.Amount, e.From, party, null, null, null, "Posted", false, sale.Id)).ToList(),
                VatRegistered: true, VatRate: 13, Products: [], Invoices: [new(sale, "INV-1", 2083, 1, "Ram", null, null, true, "Posted")]));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        var plain = Sale(party, 100);
        await MigrateAsync(plain, (TransactionType.Sale, sales, 100m));
        (await owner.Http.DeleteAsync($"/api/companies/{companyId}/invoices/{plain.Id}")).EnsureSuccessStatusCode();
        await MigrateAsync(Sale(party, 100, 13) with { Id = plain.Id }, (TransactionType.Sale, sales, 100m), (TransactionType.SaleTax, vat, 13m));

        Assert.Equal(0m, (await owner.Http.GetFromJsonAsync<PartyDto>($"/api/companies/{companyId}/parties/{party}"))!.Balance);
        Assert.Empty((await owner.Http.GetFromJsonAsync<List<TransactionDto>>($"/api/companies/{companyId}/transactions"))!);
    }

    [PostgresFact]
    public async Task An_upgrade_whose_photos_fail_keeps_the_offline_books_and_can_be_retried()
    {
        var user = await api.NewUserAsync("upgrader" + Guid.NewGuid().ToString("N")[..6]);
        var folder = Directory.CreateTempSubdirectory("lekhabook-upgrade-").FullName;
        var files = Path.Combine(folder, "files");
        var databases = new UserDatabaseFactory(folder);
        var store = new LocalBooksStore(databases, files);
        var cable = new Cable();
        var tokens = new Tokens(null);
        var client = new RudhraLekhaApi(api.Factory.CreateDefaultClient(cable), tokens, TimeProvider.System);
        var session = new SessionService(client, tokens, new Settings(), [new Opener(databases)],
            localProvider: new DeviceLocalSessionProvider(store, databases));
        var connectivity = new Switch();
        var remote = new ApiAttachmentService(client);
        var companyApi = new CompanyApi(client);
        using var engine = new DeviceSyncEngine(databases, store, session, connectivity, client, companyApi,
            remote, NullLogger<DeviceSyncEngine>.Instance);

        // Books kept with no account: one entry with its photo.
        await session.InitializeAsync();
        Assert.False(await session.HasLocalBooksAsync());
        Assert.NotNull((await session.OpenLocalBooksAsync()).Error); // new books start with an account (D65)
        databases.OpenForUser(UserDatabaseFactory.LocalOfflineUserId);
        await store.CreateLocalCompanyAsync(new CreateCompanyRequest("Offline Pasal"), UserDatabaseFactory.LocalOfflineUserId);
        databases.OpenForUser(null);
        Assert.Null((await session.OpenLocalBooksAsync()).Error);

        // "Exit Offline Mode" and back: the sign-in screen looks for the books while nobody is signed in.
        await session.SignOutAsync();
        Assert.False(session.IsSignedIn);
        Assert.True(await session.HasLocalBooksAsync());
        Assert.Null((await session.OpenLocalBooksAsync()).Error);
        var companyId = session.CurrentCompany!.CompanyId;
        var data = new SqliteDataService(store, session, engine);
        var party = await data.AddPartyAsync(companyId, new SavePartyRequest("Ram Store", "Customer", Id: Guid.CreateVersion7()));
        Assert.True(party.Ok, party.Error);
        var cash = (await data.GetMoneyAccountsAsync(companyId)).Value!.First(a => a.Type == "Cash").Id;
        var entry = await data.AddTransactionAsync(companyId, new CreateTransactionRequest(
            "PaymentIn", Today, 60m, party.Value!.Id, cash, Id: Guid.CreateVersion7(), CheckForDuplicates: false));
        Assert.True(entry.Ok, entry.Error);
        var attachments = new SqliteAttachmentService(store, remote, session, connectivity, engine);
        using (var photo = new MemoryStream(Jpeg))
        {
            var added = await attachments.UploadAttachmentAsync(companyId, photo, "bill.jpg", "image/jpeg", entry.Value!.Id);
            Assert.True(added.Ok, added.Error);
        }

        var upgrade = new OfflineUpgradeService(databases, files, session, companyApi, remote, engine);

        // A numbered sale with VAT and its own photo goes along.
        Assert.True((await store.UpdateTaxAsync(companyId, new UpdateTaxRequest(true, 13, "600000001"))).Ok);
        var invoices = new SqliteInvoiceService(store, session, engine);
        var sale = (await invoices.AddInvoiceAsync(companyId, Sale(party.Value.Id, 100, 13))).Value!.Summary;
        using (var photo = new MemoryStream(Jpeg))
        {
            Assert.True((await attachments.UploadAttachmentAsync(companyId, photo, "sale.jpg", "image/jpeg", invoiceId: sale.Id)).Ok);
        }

        // A missing local file must not silently disappear from an otherwise successful migration.
        await using (var db = databases.CreateDbContext())
        {
            var saved = await db.LocalAttachmentFiles.OrderBy(f => f.AttachmentId).FirstAsync();
            var path = saved.LocalPath;
            saved.LocalPath = Path.Combine(folder, "unavailable.jpg");
            await db.SaveChangesAsync();
            var missing = await upgrade.UpgradeWithExistingAccountAsync(user.Email, "Passw0rd-123");
            Assert.False(missing.Ok);
            Assert.True(session.IsLocalMode);
            Assert.True(databases.DatabaseExists(UserDatabaseFactory.LocalOfflineUserId));
            saved.LocalPath = path;
            await db.SaveChangesAsync();
        }

        cable.BlockUploads = true;
        var failed = await upgrade.UpgradeWithExistingAccountAsync(user.Email, "Passw0rd-123");

        Assert.False(failed.Ok);
        Assert.True(databases.DatabaseExists(UserDatabaseFactory.LocalOfflineUserId));
        // Back on the books kept on this device, so the user can see them and try again.
        Assert.True(session.IsLocalMode);
        Assert.Null(await tokens.LoadAsync());
        Assert.Single((await data.GetTransactionsAsync(companyId)).Value!, t => t.Id == entry.Value!.Id);

        // The books are on the server by now. A sale made there and one made here get the same number.
        (await user.Http.PostAsJsonAsync($"/api/companies/{companyId}/invoices", Sale(party.Value.Id, 7))).EnsureSuccessStatusCode();
        var late = (await invoices.AddInvoiceAsync(companyId, Sale(party.Value.Id, 9))).Value!.Summary;
        Assert.EndsWith("-0002", late.Number);

        cable.BlockUploads = false;
        cable.BlockDownloads = true;
        var incomplete = await upgrade.UpgradeWithExistingAccountAsync(user.Email, "Passw0rd-123");
        Assert.False(incomplete.Ok);
        Assert.True(session.IsLocalMode);
        Assert.True(databases.DatabaseExists(UserDatabaseFactory.LocalOfflineUserId));
        Assert.Single((await data.GetTransactionsAsync(companyId)).Value!, t => t.Id == entry.Value.Id);

        cable.BlockDownloads = false;
        var retried = await upgrade.UpgradeWithExistingAccountAsync(user.Email, "Passw0rd-123");

        Assert.True(retried.Ok, retried.Error);
        var onServer = await user.Http.GetFromJsonAsync<List<AttachmentDto>>(
            $"/api/companies/{companyId}/attachments?transactionId={entry.Value!.Id}");
        Assert.Single(onServer!);
        var documents = (await user.Http.GetFromJsonAsync<List<InvoiceSummaryDto>>($"/api/companies/{companyId}/invoices"))!;
        Assert.Equal(["0001", "0002", "0003"], documents.Select(d => d.Number![^4..]).Order());
        Assert.Equal(sale.Number, documents.Single(d => d.Id == sale.Id).Number);
        Assert.EndsWith("-0003", documents.Single(d => d.Id == late.Id).Number);
        Assert.Single((await user.Http.GetFromJsonAsync<List<AttachmentDto>>($"/api/companies/{companyId}/attachments?invoiceId={sale.Id}"))!);
        Assert.Equal(113m + 7m + 9m - 60m, (await user.Http.GetFromJsonAsync<PartyDto>(
            $"/api/companies/{companyId}/parties/{party.Value.Id}"))!.Balance);

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
            // Left for the system to clean.
        }
    }
}
