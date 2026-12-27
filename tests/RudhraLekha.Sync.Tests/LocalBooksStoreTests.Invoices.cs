using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;

namespace RudhraLekha.Sync.Tests;

/// <summary>Sales and purchase documents kept on the device only, and what survives a backup or a discarded change.</summary>
public sealed partial class LocalBooksStoreTests
{
    private static readonly InvoiceKind[] AllKinds = Enum.GetValues<InvoiceKind>();

    private static DateOnly LocalToday => CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);

    private static SaveInvoiceRequest Doc(string kind, Guid party, decimal amount, decimal vat = 0, Guid? source = null, Guid? product = null) =>
        InvoiceChanges.WithTotals(new SaveInvoiceRequest(Guid.CreateVersion7(), kind, LocalToday, party,
            [new("Goods", 1, amount, Taxable: vat > 0, TaxRate: vat, ProductId: product)], null!, SourceInvoiceId: source));

    private async Task<(Guid Company, Guid Party)> ShopAsync()
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        Assert.True((await _store.UpdateTaxAsync(company, new UpdateTaxRequest(true, 13, "600000001"))).Ok);
        return (company, (await _store.AddPartyAsync(company, new("Buyer", "Customer"), _userId, false)).Value!.Id);
    }

    private async Task<InvoiceSummaryDto> SaveDocAsync(Guid company, SaveInvoiceRequest request, bool queue = false)
    {
        var saved = await _store.AddInvoiceAsync(company, request, _userId, queue);
        Assert.True(saved.Ok, saved.Error);
        return saved.Value!.Summary;
    }

    private async Task<decimal> BalanceOfAsync(Guid company, Guid party) => (await _store.GetPartyAsync(company, party, AllPartyTypes)).Value!.Balance;

    [Fact]
    public async Task Without_an_account_the_device_numbers_documents_itself()
    {
        var (company, party) = await ShopAsync();
        var first = await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13));
        var second = await SaveDocAsync(company, Doc("SalesInvoice", party, 50));
        var bill = await SaveDocAsync(company, Doc("PurchaseBill", party, 10));

        Assert.EndsWith("-0001", first.Number);
        Assert.EndsWith("-0002", second.Number);
        Assert.EndsWith("-0001", bill.Number);
        Assert.Equal(153m, await BalanceOfAsync(company, party));

        Assert.True((await _store.VoidInvoiceAsync(company, second.Id, _userId, false)).Ok);
        Assert.EndsWith("-0003", (await SaveDocAsync(company, Doc("SalesInvoice", party, 1))).Number);
        Assert.Equal(104m, await BalanceOfAsync(company, party));

        await using var db = _dbFactory.CreateDbContext();
        var entry = await db.Transactions.FirstAsync(t => t.InvoiceId == first.Id);
        Assert.Equal(400, (await _store.VoidTransactionAsync(company, entry.Id, _userId, false)).StatusCode);
        Assert.False(await db.Outbox.AnyAsync());
    }

    [Fact]
    public async Task Without_registration_an_old_sale_can_get_its_vat_back_but_never_more()
    {
        var (company, party) = await ShopAsync();
        var sale = await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13));
        Assert.True((await _store.UpdateTaxAsync(company, new UpdateTaxRequest(false, 13, "600000001"))).Ok);
        Task<LocalResult<InvoiceDto>> EditAsync(SaveInvoiceRequest request) => _store.UpdateInvoiceAsync(company, sale.Id, request, _userId, false);

        var raised = await EditAsync(Doc("SalesInvoice", party, 100.10m, 13));
        Assert.Contains("can't be more than 13.00", raised.Error);
        Assert.Equal(113m, await BalanceOfAsync(company, party));

        Assert.True((await EditAsync(Doc("SalesInvoice", party, 100, 13) with { Remarks = "Delivered" })).Ok);
        Assert.True((await EditAsync(Doc("SalesInvoice", party, 50, 13))).Ok);
        Assert.True((await EditAsync(Doc("SalesInvoice", party, 100, 13))).Ok); // lowered by mistake
        Assert.True((await EditAsync(Doc("SalesInvoice", party, 500))).Ok);
        Assert.False((await EditAsync(Doc("SalesInvoice", party, 100.10m, 13))).Ok);

        var restored = (await _store.ImportCompanyBackupJsonAsync((await _store.ExportCompanyBackupJsonAsync(company)).Value!, _userId)).Value!.CompanyId;
        var copy = Assert.Single((await _store.GetInvoicesAsync(restored, AllKinds)).Value!);
        var again = await _store.UpdateInvoiceAsync(restored, copy.Id, Doc("SalesInvoice", copy.PartyId, 100, 13), _userId, false);
        Assert.True(again.Ok, again.Error);

        Assert.True((await EditAsync(Doc("SalesInvoice", party, 100, 13))).Ok);
        Assert.Equal(113m, await BalanceOfAsync(company, party));

        // Lowered while registered: that is what it charges from then on.
        Assert.True((await _store.UpdateTaxAsync(company, new UpdateTaxRequest(true, 13, "600000001"))).Ok);
        Assert.True((await EditAsync(Doc("SalesInvoice", party, 50, 13))).Ok);
        Assert.True((await _store.UpdateTaxAsync(company, new UpdateTaxRequest(false, 13, "600000001"))).Ok);
        Assert.False((await EditAsync(Doc("SalesInvoice", party, 100, 13))).Ok);
    }

    [Fact]
    public async Task Only_documents_post_to_the_built_in_sales_and_purchases_accounts()
    {
        var (company, party) = await ShopAsync();
        await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13));
        await SaveDocAsync(company, Doc("PurchaseBill", party, 70, 13));
        var cash = (await _store.GetMoneyAccountsAsync(company)).Value!.Single(a => a.Name == "Cash").Id;
        var heads = (await _store.GetCategoriesAsync(company)).Value!;
        var (sales, purchases) = (heads.Single(c => c is { BuiltIn: true, Type: "Income" }).Id, heads.Single(c => c is { BuiltIn: true, Type: "Expense" }).Id);
        var fuel = heads.Single(c => c.Name == "Fuel");
        Assert.False(fuel.BuiltIn);

        var expense = await _store.AddTransactionAsync(company, new("Expense", LocalToday, 500, cash, purchases), _userId, false);
        var income = await _store.AddTransactionAsync(company, new("OtherIncome", LocalToday, 500, sales, cash), _userId, false);
        Assert.Equal((400, 400), (expense.StatusCode, income.StatusCode));

        var entry = (await _store.AddTransactionAsync(company, new("Expense", LocalToday, 500, cash, fuel.Id), _userId, false)).Value!;
        Assert.Equal(400, (await _store.UpdateTransactionAsync(
            company, entry.Id, new(LocalToday, 500, cash, purchases), _userId, false)).StatusCode);

        // One saved before this rule must not stop a backup from being restored, and can be moved to another head.
        await using (var db = _dbFactory.CreateDbContext())
        {
            await db.Transactions.Where(t => t.Id == entry.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.ToAccountId, purchases));
        }

        var restored = await _store.ImportCompanyBackupJsonAsync((await _store.ExportCompanyBackupJsonAsync(company)).Value!, _userId);
        Assert.True(restored.Ok, restored.Error);
        Assert.True((await _store.UpdateTransactionAsync(company, entry.Id, new(LocalToday, 500, cash, fuel.Id), _userId, false)).Ok);
    }

    [Fact]
    public async Task A_sale_saved_before_its_vat_was_remembered_keeps_what_it_has()
    {
        var (company, party) = await ShopAsync();
        var sale = await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13));
        await using (var db = _dbFactory.CreateDbContext())
        {
            await db.Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.RegisteredTax, (decimal?)null));
        }

        Assert.True((await _store.UpdateTaxAsync(company, new UpdateTaxRequest(false, 13, "600000001"))).Ok);
        foreach (var (rate, ok) in new[] { (100.10m, false), (50m, true), (100m, true), (100.10m, false) })
        {
            Assert.Equal(ok, (await _store.UpdateInvoiceAsync(company, sale.Id, Doc("SalesInvoice", party, rate, 13), _userId, false)).Ok);
        }
    }

    [Fact]
    public async Task A_category_named_like_a_built_in_account_is_refused_with_the_reason()
    {
        var (company, party) = await ShopAsync();
        await SaveDocAsync(company, Doc("PurchaseBill", party, 70, 13));
        Task<LocalResult<CategoryDto>> AddAsync(string name, string type) =>
            _store.AddCategoryAsync(company, new(name, type, Guid.CreateVersion7()), _userId, false);

        var builtIn = await AddAsync("purchases", "Expense");
        Assert.Equal((409, "\"Purchases\" is kept for sales and purchase documents. Choose another name."), (builtIn.StatusCode, builtIn.Error));
        Assert.Equal("There is already a category with that name.", (await AddAsync("fuel", "Expense")).Error);
        Assert.True((await AddAsync("Purchases", "Income")).Ok);
    }

    [Fact]
    public async Task A_backup_brings_documents_back_whole_under_new_ids()
    {
        var (company, party) = await ShopAsync();
        var product = (await _store.AddProductAsync(company, new("Rice", "bag", 100), _userId, false)).Value!.Id;
        var proforma = await SaveDocAsync(company, Doc("SalesProforma", party, 100, 13));
        var invoice = await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13, proforma.Id, product));
        var voided = await SaveDocAsync(company, Doc("PurchaseBill", party, 70, 13));
        await _store.VoidInvoiceAsync(company, voided.Id, _userId, false);

        var restored = await _store.ImportCompanyBackupJsonAsync((await _store.ExportCompanyBackupJsonAsync(company)).Value!, _userId);

        Assert.True(restored.Ok, restored.Error);
        var copy = restored.Value!.CompanyId;
        var documents = (await _store.GetInvoicesAsync(copy, AllKinds)).Value!;
        Assert.Equal(3, documents.Count);
        var newInvoice = documents.Single(d => d.Kind == "SalesInvoice");
        var newProforma = documents.Single(d => d.Kind == "SalesProforma");
        Assert.NotEqual(invoice.Id, newInvoice.Id);
        Assert.Equal((invoice.Number, invoice.Totals), (newInvoice.Number, newInvoice.Totals));
        Assert.Equal(newInvoice.Id, newProforma.ConvertedToId);
        Assert.Equal("Void", documents.Single(d => d.Kind == "PurchaseBill").Status);
        var newParty = (await _store.GetPartiesAsync(copy, AllPartyTypes)).Value!.Single();
        Assert.Equal((113m, newInvoice.PartyId), (newParty.Balance, newParty.Id));
        var newProduct = (await _store.GetProductsAsync(copy)).Value!.Single();
        Assert.Equal(newProduct.Id, (await _store.GetInvoiceAsync(copy, newInvoice.Id, AllKinds)).Value!.Lines[0].ProductId);
        Assert.NotEqual(product, newProduct.Id);

        // The copy can be worked on: its accounts and entries are found again by the ids derived from the new ones.
        Assert.True((await _store.UpdateInvoiceAsync(copy, newInvoice.Id, Doc("SalesInvoice", newParty.Id, 200, 13), _userId, false)).Ok);
        Assert.EndsWith("-0002", (await SaveDocAsync(copy, Doc("SalesInvoice", newParty.Id, 10, 13))).Number);
        Assert.Equal(237.30m, await BalanceOfAsync(copy, newParty.Id));
        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(1, await db.Accounts.CountAsync(a => a.CompanyId == copy && a.Role == BookRole.Sales));
        Assert.Equal(113m, await BalanceOfAsync(company, party));
    }

    [Fact]
    public async Task A_backup_whose_amounts_were_changed_is_refused()
    {
        var (company, party) = await ShopAsync();
        await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13));
        var json = (await _store.ExportCompanyBackupJsonAsync(company)).Value!;
        var backup = JsonSerializer.Deserialize<MigrateOfflineCompanyRequest>(json, LocalBooksStore.SyncJson)!;
        var changedEntry = backup with
        {
            Transactions = backup.Transactions.Select(t => t.Type == "Sale" ? t with { Amount = 1 } : t).ToList(),
        };
        var missingEntry = backup with { Transactions = backup.Transactions.Where(t => t.Type != "SaleTax").ToList() };

        foreach (var bad in new[] { changedEntry, missingEntry })
        {
            var result = await _store.ImportCompanyBackupJsonAsync(JsonSerializer.Serialize(bad, LocalBooksStore.SyncJson), _userId);
            Assert.False(result.Ok);
        }

        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(1, await db.Companies.CountAsync());
    }

    [Fact]
    public async Task Discarding_a_refused_document_removes_all_of_it_and_frees_what_was_made_from_it()
    {
        var (company, party) = await ShopAsync();
        var proforma = await SaveDocAsync(company, Doc("SalesProforma", party, 100, 13), queue: true);
        var invoice = await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13, proforma.Id), queue: true);
        Assert.True((await _store.SaveLocalAttachmentAsync(
            company, null, "bill.jpg", "image/jpeg", [1, 2, 3], _userId, true, invoice.Id)).Ok);
        await using var db = _dbFactory.CreateDbContext();
        async Task DiscardAsync(Guid id) => await _store.DiscardOutboxItemAsync((await db.Outbox.AsNoTracking().SingleAsync(o => o.EntityId == id)).Id);

        await DiscardAsync(proforma.Id);
        Assert.Null((await db.Invoices.AsNoTracking().SingleAsync()).SourceInvoiceId);
        var queued = await db.Outbox.AsNoTracking().SingleAsync(o => o.EntityType == SyncEntityType.Invoice);
        Assert.Null(JsonSerializer.Deserialize<SaveInvoiceRequest>(queued.PayloadJson, LocalBooksStore.SyncJson)!.SourceInvoiceId);

        await DiscardAsync(invoice.Id);
        Assert.False(await db.Invoices.AnyAsync() || await db.Transactions.AnyAsync() || await db.Attachments.AnyAsync()
            || await db.LocalAttachmentFiles.AnyAsync());
        Assert.Equal(0m, await BalanceOfAsync(company, party));
    }

    [Fact]
    public async Task Discarding_a_refused_party_takes_its_documents_along()
    {
        var company = (await ShopAsync()).Company;
        var party = (await _store.AddPartyAsync(company, new("New", "Customer"), _userId, true)).Value!.Id;
        await SaveDocAsync(company, Doc("SalesInvoice", party, 100, 13), queue: true);
        await using var db = _dbFactory.CreateDbContext();
        await _store.DiscardOutboxItemAsync((await db.Outbox.SingleAsync(o => o.EntityId == party)).Id);
        Assert.False(await db.Invoices.AnyAsync() || await db.Transactions.AnyAsync() || await db.Outbox.AnyAsync());
    }
}
