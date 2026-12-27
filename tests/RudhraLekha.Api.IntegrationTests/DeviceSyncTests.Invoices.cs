using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.Testing;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Sales and purchase documents entered on a phone (D53–D56).</summary>
public sealed partial class DeviceSyncTests
{
    private static SaveInvoiceRequest Sale(Guid party, decimal amount, decimal vat = 0, Guid? source = null, string kind = "SalesInvoice") =>
        InvoiceChanges.WithTotals(new SaveInvoiceRequest(Guid.CreateVersion7(), kind, Today, party,
            [new("Goods", 1, amount, Taxable: vat > 0, TaxRate: vat)], null!, SourceInvoiceId: source));

    private static async Task SetVatAsync(Phone phone, bool registered)
    {
        Assert.True((await phone.Companies.UpdateTaxAsync(phone.CompanyId, new UpdateTaxRequest(registered, 13, "600000001"))).Ok);
        await phone.SyncAsync();
    }

    private static async Task<InvoiceDto> SaveAsync(Phone phone, SaveInvoiceRequest request)
    {
        var saved = await phone.Invoices.AddInvoiceAsync(phone.CompanyId, request);
        Assert.True(saved.Ok, saved.Error);
        return saved.Value!;
    }

    private static async Task<decimal> PartyBalanceAsync(Phone phone) => (await phone.Data.GetPartyAsync(phone.CompanyId, phone.Party)).Value!.Balance;

    [PostgresFact]
    public async Task A_sale_made_offline_is_provisional_until_the_server_numbers_it()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        await SetVatAsync(phone, true);
        phone.GoOffline();
        var product = await phone.Invoices.AddProductAsync(phone.CompanyId, new SaveProductRequest("Rice", "bag", 100));
        Assert.True(product.Ok, product.Error);

        var saved = await SaveAsync(phone, Sale(phone.Party, 100, 13));
        Assert.Null(saved.Summary.Number);
        Assert.Equal(113m, await PartyBalanceAsync(phone));
        var edited = await phone.Invoices.UpdateInvoiceAsync(phone.CompanyId, saved.Summary.Id, Sale(phone.Party, 200, 13));
        Assert.True(edited.Ok, edited.Error);
        await using var db = phone.Databases.CreateDbContext();
        Assert.Equal(2, await db.Outbox.CountAsync()); // the edit went into the unsent document

        await phone.SyncAsync();

        Assert.Equal(SyncState.Synced, phone.Engine.State);
        var local = (await phone.Invoices.GetInvoiceAsync(phone.CompanyId, saved.Summary.Id)).Value!;
        var server = await phone.ServerGetAsync<InvoiceDto>($"invoices/{saved.Summary.Id}");
        Assert.EndsWith("-0001", local.Summary.Number);
        Assert.Equal(server.Summary.Number, local.Summary.Number);
        Assert.Equal(226m, await PartyBalanceAsync(phone));
        Assert.Equal(226m, (await phone.ServerGetAsync<PartyDto>($"parties/{phone.Party}")).Balance);
        var entries = (await phone.Data.GetTransactionsAsync(phone.CompanyId)).Value!;
        Assert.Equal((await phone.ServerEntriesAsync()).Select(e => e.Id).Order(), entries.Select(e => e.Id).Order());
        Assert.All(entries, e => Assert.Equal(local.Summary.Number, e.VoucherNo));
        Assert.False(await db.Transactions.AnyAsync(t => t.Version == 0));
        Assert.Equal("Rice", Assert.Single(await phone.ServerGetAsync<List<ProductDto>>("products")).Name);
        Assert.Equal(1, await db.Accounts.CountAsync(a => a.Role == BookRole.Sales));
    }

    [PostgresFact]
    public async Task Two_phones_selling_offline_agree_on_the_accounts_and_numbers()
    {
        await using var first = await Phone.ForNewCompanyAsync(api);
        await SetVatAsync(first, true);
        await using var second = await Phone.SignedInAsync(api, first.User, first.CompanyId);
        first.GoOffline();
        second.GoOffline();
        await SaveAsync(first, Sale(first.Party, 100, 13));
        await SaveAsync(second, Sale(first.Party, 50, 13));

        await first.SyncAsync();
        await second.SyncAsync();
        await first.SyncAsync();

        foreach (var phone in new[] { first, second })
        {
            Assert.Equal(SyncState.Synced, phone.Engine.State);
            var all = (await phone.Invoices.GetInvoicesAsync(first.CompanyId)).Value!;
            Assert.Equal(["0001", "0002"], all.Select(i => i.Number![^4..]).Order());
            await using var db = phone.Databases.CreateDbContext();
            Assert.Equal(1, await db.Accounts.CountAsync(a => a.Role == BookRole.Vat));
            Assert.Equal(169.5m, (await phone.Data.GetPartyAsync(first.CompanyId, first.Party)).Value!.Balance);
        }
    }

    [PostgresFact]
    public async Task A_lost_push_reply_neither_repeats_nor_loses_the_document()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var saved = await SaveAsync(phone, Sale(phone.Party, 100));
        phone.Cable.DropPushReply = true;
        await phone.SyncAsync();
        Assert.Null((await phone.Invoices.GetInvoiceAsync(phone.CompanyId, saved.Summary.Id)).Value!.Summary.Number);
        Assert.True((await phone.Invoices.UpdateInvoiceAsync(phone.CompanyId, saved.Summary.Id, Sale(phone.Party, 150))).Ok);

        await phone.SyncAsync();

        var server = Assert.Single(await phone.ServerGetAsync<List<InvoiceSummaryDto>>("invoices"));
        Assert.Equal((150m, "0001"), (server.Totals.Total, server.Number![^4..]));
        Assert.Equal(150m, await PartyBalanceAsync(phone));
        Assert.Equal(SyncState.Synced, phone.Engine.State);
    }

    [PostgresFact]
    public async Task An_edit_waiting_behind_a_lost_reply_does_not_replace_somebody_elses()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var id = (await SaveAsync(phone, Sale(phone.Party, 100))).Summary.Id;
        phone.Cable.DropPushReply = true;
        await phone.SyncAsync();
        (await phone.Server.PutAsJsonAsync($"/api/companies/{phone.CompanyId}/invoices/{id}", Sale(phone.Party, 200))).EnsureSuccessStatusCode();
        Assert.True((await phone.Invoices.UpdateInvoiceAsync(phone.CompanyId, id, Sale(phone.Party, 150))).Ok);

        await phone.SyncAsync();

        Assert.StartsWith("Conflict", Assert.Single(await phone.Engine.GetIssuesAsync()).Error);
        Assert.Equal(200m, (await phone.ServerGetAsync<InvoiceDto>($"invoices/{id}")).Summary.Totals.Total);
    }

    [PostgresFact]
    public async Task A_backup_made_between_sending_and_downloading_can_be_restored()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var id = (await SaveAsync(phone, Sale(phone.Party, 100))).Summary.Id;
        phone.Cable.BlockDownloads = true;
        await phone.SyncAsync();
        Assert.NotNull((await phone.Invoices.GetInvoiceAsync(phone.CompanyId, id)).Value!.Summary.Number);

        var backup = await phone.Backup.ExportCompanyJsonAsync(phone.CompanyId);
        var request = System.Text.Json.JsonSerializer.Deserialize<MigrateOfflineCompanyRequest>(backup.Value!, Data.Sqlite.LocalBooksStore.SyncJson)!;
        var (books, errors) = OfflineSnapshot.Read(request, SnapshotPurpose.Restore, Guid.NewGuid(), DateTime.UtcNow);

        Assert.Empty(errors);
        Assert.Equal(1, Assert.Single(books!.Invoices).Sequence);
    }

    [PostgresFact]
    public async Task A_queued_edit_keeps_its_entries_through_a_download_and_a_conflict_can_be_discarded()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        var saved = await SaveAsync(phone, Sale(phone.Party, 100));
        await phone.SyncAsync();
        phone.GoOffline();
        Assert.True((await phone.Invoices.UpdateInvoiceAsync(phone.CompanyId, saved.Summary.Id, Sale(phone.Party, 300))).Ok);
        (await phone.Server.PutAsJsonAsync($"/api/companies/{phone.CompanyId}/invoices/{saved.Summary.Id}", Sale(phone.Party, 200))).EnsureSuccessStatusCode();

        await phone.SyncAsync();

        // Refused as a conflict; what the user typed is still what the phone shows, balance included.
        var issue = Assert.Single(await phone.Engine.GetIssuesAsync());
        Assert.StartsWith("Conflict", issue.Error);
        Assert.Equal(300m, await PartyBalanceAsync(phone));

        await phone.Engine.DiscardIssueAsync(issue.Id);
        await phone.SyncAsync();
        Assert.Equal(200m, await PartyBalanceAsync(phone));
        Assert.Equal(200m, (await phone.Invoices.GetInvoiceAsync(phone.CompanyId, saved.Summary.Id)).Value!.Lines.Single().Rate);
    }

    [PostgresFact]
    public async Task A_document_voided_before_it_was_sent_never_reaches_the_server()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var saved = await SaveAsync(phone, Sale(phone.Party, 100));
        Assert.True((await phone.Invoices.VoidInvoiceAsync(phone.CompanyId, saved.Summary.Id)).Ok);
        await phone.SyncAsync();
        Assert.Empty(await phone.ServerGetAsync<List<InvoiceSummaryDto>>("invoices"));
        Assert.Equal(0m, await PartyBalanceAsync(phone));

        var sent = await SaveAsync(phone, Sale(phone.Party, 40));
        await phone.SyncAsync();
        Assert.True((await phone.Invoices.VoidInvoiceAsync(phone.CompanyId, sent.Summary.Id)).Ok);
        await phone.SyncAsync();
        Assert.Equal("Void", Assert.Single(await phone.ServerGetAsync<List<InvoiceSummaryDto>>("invoices")).Status);
    }

    [PostgresFact]
    public async Task Vat_the_server_counts_as_cost_leaves_no_stray_entry_on_the_phone()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        await SetVatAsync(phone, true);
        phone.GoOffline();
        var bill = await SaveAsync(phone, Sale(phone.Party, 100, 13, kind: "PurchaseBill"));
        Assert.True(bill.Summary.TaxClaimable);
        (await phone.Server.PutAsJsonAsync($"/api/companies/{phone.CompanyId}/tax", new UpdateTaxRequest(false, 13, null))).EnsureSuccessStatusCode();

        await phone.SyncAsync();

        Assert.Equal(-113m, await PartyBalanceAsync(phone));
        Assert.Equal(113m, Assert.Single((await phone.Data.GetTransactionsAsync(phone.CompanyId)).Value!).Amount);
    }

    [PostgresFact]
    public async Task A_phone_can_put_back_vat_that_was_lowered_elsewhere_after_registration_ended()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        await SetVatAsync(phone, true);
        var sale = (await SaveAsync(phone, Sale(phone.Party, 100, 13))).Summary.Id;
        await phone.SyncAsync();
        await SetVatAsync(phone, false);
        (await phone.Server.PutAsJsonAsync($"/api/companies/{phone.CompanyId}/invoices/{sale}", Sale(phone.Party, 100) with { Id = sale })).EnsureSuccessStatusCode();
        await phone.SyncAsync();
        Assert.Equal(100m, await PartyBalanceAsync(phone));

        phone.GoOffline();
        var restored = await phone.Invoices.UpdateInvoiceAsync(phone.CompanyId, sale, Sale(phone.Party, 100, 13) with { Id = sale });
        Assert.True(restored.Ok, restored.Error);
        await phone.SyncAsync();

        var onServer = await phone.Server.GetFromJsonAsync<InvoiceDto>($"/api/companies/{phone.CompanyId}/invoices/{sale}");
        Assert.Equal(13m, onServer!.Summary.Totals.Tax);
    }

    [PostgresFact]
    public async Task A_proforma_with_a_photo_and_its_invoice_made_offline_arrive_together()
    {
        await using var phone = await Phone.ForNewCompanyAsync(api);
        phone.GoOffline();
        var proforma = (await SaveAsync(phone, Sale(phone.Party, 100, kind: "SalesProforma"))).Summary.Id;
        using (var photo = new MemoryStream(Jpeg))
        {
            Assert.True((await phone.Files.UploadAttachmentAsync(phone.CompanyId, photo, "bill.jpg", "image/jpeg", invoiceId: proforma)).Ok);
        }

        var invoice = (await SaveAsync(phone, Sale(phone.Party, 100, source: proforma))).Summary.Id;
        Assert.Equal(invoice, (await phone.Invoices.GetInvoiceAsync(phone.CompanyId, proforma)).Value!.Summary.ConvertedToId);
        Assert.Equal(409, (await phone.Invoices.AddInvoiceAsync(phone.CompanyId, Sale(phone.Party, 100, source: proforma))).StatusCode);

        phone.Cable.DropUploadReply = true;
        await phone.SyncAsync();
        await phone.SyncAsync();

        Assert.Equal(invoice, (await phone.ServerGetAsync<InvoiceDto>($"invoices/{proforma}")).Summary.ConvertedToId);
        Assert.Single(await phone.ServerGetAsync<List<AttachmentDto>>($"attachments?invoiceId={proforma}"));
        Assert.Single((await phone.Files.GetAttachmentsAsync(phone.CompanyId, invoiceId: proforma)).Value!);
        Assert.Equal(0, phone.Engine.PendingCount);
    }

    [PostgresFact]
    public async Task Staff_rights_on_documents_apply_before_anything_is_saved_on_the_phone()
    {
        await using var owner = await Phone.ForNewCompanyAsync(api);
        await SaveAsync(owner, Sale(owner.Party, 10, kind: "PurchaseBill"));
        await owner.SyncAsync();
        var staff = await api.NewUserAsync();
        await ApiFixture.AddMemberAsync(owner.User, owner.CompanyId, staff, "EntryPerson", [Permission.SalesView, Permission.CustomersView]);
        await using var phone = await Phone.SignedInAsync(api, staff, owner.CompanyId);

        Assert.Equal(403, (await phone.Invoices.AddInvoiceAsync(owner.CompanyId, Sale(owner.Party, 5))).StatusCode);
        Assert.Empty((await phone.Invoices.GetInvoicesAsync(owner.CompanyId)).Value!);
        Assert.Equal(403, (await phone.Invoices.GetProductsAsync(owner.CompanyId)).StatusCode);
        // The balance is complete all the same (plan § 4.2).
        Assert.Equal(-10m, (await phone.Data.GetPartyAsync(owner.CompanyId, owner.Party)).Value!.Balance);
    }
}
