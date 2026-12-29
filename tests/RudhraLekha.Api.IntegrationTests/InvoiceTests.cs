using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Sales and purchase documents through the API (D50–D57).</summary>
public sealed class InvoiceTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    private static DateOnly Today => CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);

    // The worked example: taxable 855.00, exempt 427.50, VAT 111.15, total 1,393.65.
    private static readonly InvoiceLineRequest[] ExampleLines =
    [
        new("Rice", 10, 100, "bag", "Percent", 10, Taxable: true, TaxRate: 13),
        new("Transport", 2, 250, null, "Amount", 50),
    ];

    private static SaveInvoiceRequest Document(string kind, Guid party, IReadOnlyList<InvoiceLineRequest>? lines = null, Guid? source = null) =>
        InvoiceChanges.WithTotals(new SaveInvoiceRequest(Guid.CreateVersion7(), kind, Today, party, lines ?? ExampleLines,
            null!, "Percent", lines is null ? 5 : 0, SourceInvoiceId: source));

    private static SaveInvoiceRequest Plain(string kind, Guid party, decimal amount, Guid? source = null) =>
        Document(kind, party, [new("Goods", 1, amount)], source);

    [PostgresFact]
    public async Task A_sale_is_numbered_and_posted_once_however_often_it_is_sent()
    {
        var books = await SetUpAsync();
        var request = Document("SalesInvoice", books.Customer);

        var saved = await books.SaveAsync(request);
        var again = await books.SaveAsync(request);

        Assert.Matches(@"^INV-20\d\d/\d\d-0001$", saved.Summary.Number);
        Assert.Equal(saved.Summary.Number, again.Summary.Number);
        Assert.Equal("Customer", saved.Summary.PartyName);
        Assert.Equal([45m, 22.50m], saved.Lines.Select(l => l.BillDiscount));
        Assert.Equal(1393.65m, await books.BalanceAsync(books.Customer));
        var entries = await books.EntriesAsync();
        Assert.Equal([("Sale", 1282.50m), ("SaleTax", 111.15m)], entries.OrderBy(e => e.Type).Select(e => (e.Type, e.Amount)));
        Assert.All(entries, e => Assert.Equal((saved.Summary.Id, saved.Summary.Number), (e.InvoiceId!.Value, e.VoucherNo)));

        var ledger = await books.GetAsync<LedgerDto>($"parties/{books.Customer}/ledger");
        var line = Assert.Single(ledger.Lines);
        Assert.Equal((1393.65m, saved.Summary.Id), (line.Debit, line.InvoiceId!.Value));
        Assert.Equal(1393.65m, ledger.ClosingBalance);

        await using var scope = api.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
        var versions = await db.Accounts.Where(a => a.CompanyId == books.CompanyId).Select(a => a.Version)
            .Concat(db.Transactions.Where(t => t.CompanyId == books.CompanyId).Select(t => t.Version))
            .Concat(db.Invoices.Where(i => i.CompanyId == books.CompanyId).Select(i => i.Version)).ToListAsync();
        Assert.Equal(versions.Count, versions.Distinct().Count());
        Assert.Equal(versions.Max(), await db.CompanySyncStates.Where(s => s.CompanyId == books.CompanyId).Select(s => s.LastVersion).SingleAsync());
        Assert.Single(await db.AuditLogs.Where(a => a.EntityId == saved.Summary.Id).ToListAsync());
    }

    [PostgresFact]
    public async Task Editing_rewrites_the_entries_and_voiding_takes_them_back_without_reusing_the_number()
    {
        var books = await SetUpAsync();
        var first = await books.SaveAsync(Document("SalesInvoice", books.Customer));

        var edited = await books.PutAsync(first.Summary.Id, Plain("SalesInvoice", books.Customer, 500) with { Remarks = "No VAT now" });

        Assert.Equal(first.Summary.Number, edited.Summary.Number);
        Assert.Equal(500m, await books.BalanceAsync(books.Customer));
        Assert.Equal(500m, Assert.Single(await books.EntriesAsync()).Amount);
        Assert.Single(edited.Lines);

        // Back to two entries: the voided VAT entry is used again.
        await books.PutAsync(first.Summary.Id, Document("SalesInvoice", books.Customer));
        Assert.Equal(1393.65m, await books.BalanceAsync(books.Customer));

        Assert.Equal(HttpStatusCode.NoContent, await books.VoidAsync(first.Summary.Id));
        Assert.Equal(HttpStatusCode.NoContent, await books.VoidAsync(first.Summary.Id));
        Assert.Equal(0m, await books.BalanceAsync(books.Customer));
        Assert.Empty(await books.EntriesAsync());
        Assert.Equal("Void", (await books.GetAsync<InvoiceDto>($"invoices/{first.Summary.Id}")).Summary.Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await books.Http.PutAsJsonAsync($"{books.Url}/invoices/{first.Summary.Id}", Document("SalesInvoice", books.Customer))).StatusCode);
        Assert.EndsWith("-0002", (await books.SaveAsync(Document("SalesInvoice", books.Customer))).Summary.Number);
    }

    [PostgresFact]
    public async Task A_saved_document_keeps_the_details_it_was_issued_with()
    {
        var books = await SetUpAsync();
        var saved = await books.SaveAsync(Document("SalesInvoice", books.Customer));
        (await books.Http.PutAsJsonAsync($"{books.Url}/parties/{books.Customer}", new SavePartyRequest("Renamed", "Customer", Pan: "999"))).EnsureSuccessStatusCode();
        await books.SetTaxAsync(true, 20);

        var after = await books.GetAsync<InvoiceDto>($"invoices/{saved.Summary.Id}");

        Assert.Equal(("Customer", 111.15m), (after.Summary.PartyName, after.Summary.Totals.Tax));
        var edited = await books.PutAsync(saved.Summary.Id, Document("SalesInvoice", books.Customer) with { Remarks = "Same party" });
        Assert.Equal("Customer", edited.Summary.PartyName);
        Assert.Equal("Supplier", (await books.PutAsync(saved.Summary.Id, Document("SalesInvoice", books.Supplier))).Summary.PartyName);
    }

    [PostgresFact]
    public async Task A_purchase_puts_vat_in_its_own_account_or_in_the_cost()
    {
        var books = await SetUpAsync();
        await books.SaveAsync(Document("PurchaseBill", books.Supplier) with { SupplierBillNo = " A-17 " });
        Assert.Equal(-1393.65m, await books.BalanceAsync(books.Supplier));
        Assert.Equal(["Purchase", "PurchaseTax"], (await books.EntriesAsync()).Select(e => e.Type).Order());

        await books.SetTaxAsync(false, 13);
        var second = await books.SaveAsync(Document("PurchaseBill", books.Supplier));
        Assert.False(second.Summary.TaxClaimable);
        var entry = Assert.Single(await books.EntriesAsync(), e => e.InvoiceId == second.Summary.Id);
        Assert.Equal(("Purchase", 1393.65m), (entry.Type, entry.Amount));
        await books.TrialBalanceIsZeroAsync(api);
    }

    [PostgresFact]
    public async Task Registers_and_the_vat_summary_equal_the_ledgers()
    {
        var books = await SetUpAsync();
        await books.SaveAsync(Document("SalesInvoice", books.Customer));
        await books.SaveAsync(Plain("SalesInvoice", books.Customer, 250.55m));
        await books.SaveAsync(Document("PurchaseBill", books.Supplier));
        await books.SaveAsync(Document("SalesProforma", books.Customer));
        await books.VoidAsync((await books.SaveAsync(Document("SalesInvoice", books.Customer))).Summary.Id);
        await books.SetTaxAsync(false, 13);
        await books.SaveAsync(Document("PurchaseBill", books.Supplier));

        var documents = await books.GetAsync<List<InvoiceSummaryDto>>("invoices");
        var sales = InvoiceReports.Register(documents, InvoiceKind.SalesInvoice, ReportRange.All);
        var purchases = InvoiceReports.Register(documents, InvoiceKind.PurchaseBill, ReportRange.All);
        var vat = InvoiceReports.Vat(documents, ReportRange.All);

        await using var scope = api.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
        var posted = db.Transactions.Where(t => t.CompanyId == books.CompanyId && t.Status == TransactionStatus.Posted);
        async Task<decimal> CreditOf(BookRole role) =>
            await posted.Where(t => db.Accounts.Any(a => a.Id == t.FromAccountId && a.Role == role)).SumAsync(t => t.Amount)
            - await posted.Where(t => db.Accounts.Any(a => a.Id == t.ToAccountId && a.Role == role)).SumAsync(t => t.Amount);
        Assert.Equal((3, 2), (sales.Count, purchases.Count));
        Assert.Equal(await books.BalanceAsync(books.Customer), sales.Sum(r => r.Total));
        Assert.Equal(await books.BalanceAsync(books.Supplier), -purchases.Sum(r => r.Total));
        Assert.Equal(await CreditOf(BookRole.Sales), sales.Sum(r => r.Taxable + r.Exempt));
        Assert.Equal(-await CreditOf(BookRole.Purchases), purchases.Sum(r => r.Taxable + r.Exempt) + vat.UnclaimableTax);
        Assert.Equal(await CreditOf(BookRole.Vat), vat.Net);
        Assert.Equal((111.15m, 111.15m, 111.15m), (vat.OutputTax, vat.InputTax, vat.UnclaimableTax));
    }

    [PostgresFact]
    public async Task Wrong_documents_are_refused_and_change_nothing()
    {
        var books = await SetUpAsync();
        var good = Document("SalesInvoice", books.Customer);
        async Task Refused(SaveInvoiceRequest request, string field)
        {
            var response = await books.Http.PostAsJsonAsync($"{books.Url}/invoices", request with { Id = Guid.CreateVersion7() });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync());
        }

        await Refused(good with { Totals = good.Totals with { Total = 1393.64m } }, "totals");
        await Refused(good with { Lines = [] }, "lines");
        await Refused(good with { Kind = "Quote" }, "kind");
        await Refused(good with { Date = Today.AddDays(1) }, "date");
        await Refused(good with { DueDate = Today.AddDays(-1) }, "dueDate");
        await Refused(good with { PartyId = books.Cash }, "partyId");
        await Refused(good with { Lines = [good.Lines[0] with { Quantity = -1 }] }, "lines[0].quantity");
        await books.SetTaxAsync(false, 13);
        await Refused(good, "tax");

        Assert.Empty(await books.GetAsync<List<InvoiceSummaryDto>>("invoices"));
        Assert.Equal(0m, await books.BalanceAsync(books.Customer));
    }

    [PostgresFact]
    public async Task Entries_of_a_document_only_change_through_it()
    {
        var books = await SetUpAsync();
        var saved = await books.SaveAsync(Plain("SalesInvoice", books.Customer, 100));
        var entry = Assert.Single(await books.EntriesAsync());

        var edit = await books.Http.PutAsJsonAsync($"{books.Url}/transactions/{entry.Id}",
            new UpdateTransactionRequest(Today, 1, entry.FromAccountId, entry.ToAccountId));
        var remove = await books.Http.DeleteAsync($"{books.Url}/transactions/{entry.Id}");
        var add = await books.Http.PostAsJsonAsync($"{books.Url}/transactions",
            new CreateTransactionRequest("Sale", Today, 5, entry.FromAccountId, entry.ToAccountId));
        var push = await books.PushAsync(new PushItem("Transaction", "Void", JsonSerializer.Serialize(new SyncVoidPayload(entry.Id)), "k"));

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.Conflict, HttpStatusCode.BadRequest],
            new[] { edit.StatusCode, remove.StatusCode, add.StatusCode });
        Assert.False(push.Ok);
        Assert.Equal(100m, await books.BalanceAsync(books.Customer));

        // A payment for the same amount on the same day is not a repeat of the sale.
        var paid = await books.Http.PostAsJsonAsync($"{books.Url}/transactions",
            new CreateTransactionRequest("PaymentIn", Today, 100, books.Customer, books.Cash, CheckForDuplicates: true));
        Assert.Equal(HttpStatusCode.Created, paid.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await books.Http.DeleteAsync($"{books.Url}/parties/{books.Customer}")).StatusCode);
        Assert.NotNull(saved.Summary.Number);
    }

    [PostgresFact]
    public async Task A_proforma_posts_nothing_and_converts_once_until_that_document_is_voided()
    {
        var books = await SetUpAsync();
        var proforma = (await books.SaveAsync(Document("SalesProforma", books.Customer))).Summary;
        Assert.StartsWith("PI-", proforma.Number);
        Assert.Empty(await books.EntriesAsync());
        async Task<HttpStatusCode> Post(SaveInvoiceRequest r) => (await books.Http.PostAsJsonAsync($"{books.Url}/invoices", r)).StatusCode;

        Assert.Equal(HttpStatusCode.BadRequest, await Post(Document("PurchaseBill", books.Customer, source: proforma.Id)));
        var invoice = (await books.SaveAsync(Document("SalesInvoice", books.Customer, source: proforma.Id))).Summary;

        var converted = (await books.GetAsync<InvoiceDto>($"invoices/{proforma.Id}")).Summary;
        Assert.Equal((invoice.Id, invoice.Number), (converted.ConvertedToId, converted.ConvertedToNumber));
        Assert.Equal(HttpStatusCode.Conflict, await Post(Document("SalesInvoice", books.Customer, source: proforma.Id)));
        Assert.Equal(HttpStatusCode.Conflict,
            (await books.Http.PutAsJsonAsync($"{books.Url}/invoices/{proforma.Id}", Document("SalesProforma", books.Customer))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, await books.VoidAsync(proforma.Id));

        Assert.Equal(HttpStatusCode.NoContent, await books.VoidAsync(invoice.Id));
        Assert.Null((await books.GetAsync<InvoiceDto>($"invoices/{proforma.Id}")).Summary.ConvertedToId);
        Assert.Equal(HttpStatusCode.OK, await Post(Document("SalesInvoice", books.Customer, source: proforma.Id)));
    }

    [PostgresFact]
    public async Task Documents_saved_at_the_same_moment_get_consecutive_numbers_and_one_conversion_wins()
    {
        var books = await SetUpAsync();
        var saved = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => books.SaveAsync(Plain("SalesInvoice", books.Customer, 10))));
        Assert.Equal(Enumerable.Range(1, 12).Select(n => n.ToString("0000")), saved.Select(s => s.Summary.Number![^4..]).Order());
        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<PostgresDbContext>().Accounts;
            Assert.Equal(1, await accounts.CountAsync(a => a.CompanyId == books.CompanyId && a.Role == BookRole.Sales));
        }

        var proforma = (await books.SaveAsync(Plain("SalesProforma", books.Customer, 10))).Summary.Id;
        var tries = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            books.Http.PostAsJsonAsync($"{books.Url}/invoices", Plain("SalesInvoice", books.Customer, 10, proforma))));
        Assert.Single(tries, t => t.StatusCode == HttpStatusCode.OK);
    }

    [PostgresFact]
    public async Task Another_companys_ids_are_useless()
    {
        var (mine, theirs) = (await SetUpAsync(), await SetUpAsync());
        var product = Guid.CreateVersion7();
        (await theirs.Http.PostAsJsonAsync($"{theirs.Url}/products", new SaveProductRequest("Secret", Id: product))).EnsureSuccessStatusCode();
        var proforma = (await theirs.SaveAsync(Document("SalesProforma", theirs.Customer))).Summary.Id;
        var invoice = (await theirs.SaveAsync(Document("SalesInvoice", theirs.Customer))).Summary.Id;

        async Task<HttpStatusCode> Post(SaveInvoiceRequest r) => (await mine.Http.PostAsJsonAsync($"{mine.Url}/invoices", r)).StatusCode;
        Assert.Equal(HttpStatusCode.BadRequest, await Post(Document("SalesInvoice", theirs.Customer)));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(Document("SalesInvoice", mine.Customer, source: proforma)));
        Assert.Equal(HttpStatusCode.Conflict, await Post(Document("SalesInvoice", mine.Customer) with { Id = invoice }));
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Http.GetAsync($"{mine.Url}/invoices/{invoice}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Http.PutAsJsonAsync($"{mine.Url}/invoices/{invoice}", Document("SalesInvoice", mine.Customer))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await mine.VoidAsync(invoice));
        Assert.Equal(HttpStatusCode.Forbidden, (await mine.Http.GetAsync($"{theirs.Url}/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Http.PutAsJsonAsync($"{mine.Url}/products/{product}", new SaveProductRequest("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Http.DeleteAsync($"{mine.Url}/products/{product}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await mine.AttachAsync(invoice)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mine.Http.GetAsync($"{mine.Url}/attachments?invoiceId={invoice}")).StatusCode);

        // A product link is only a reference: one from elsewhere is dropped.
        var saved = await mine.SaveAsync(Document("SalesInvoice", mine.Customer, [new("Copied", 1, 5, ProductId: product)]));
        Assert.Null(saved.Lines[0].ProductId);
    }

    [PostgresFact]
    public async Task Each_side_needs_its_own_rights()
    {
        var books = await SetUpAsync();
        var purchase = (await books.SaveAsync(Document("PurchaseBill", books.Supplier))).Summary.Id;
        var sale = (await books.SaveAsync(Document("SalesInvoice", books.Customer))).Summary.Id;
        var seller = await api.NewUserAsync();
        await ApiFixture.AddMemberAsync(books.Owner, books.CompanyId, seller, "EntryPerson",
            [Permission.SalesCreate, Permission.SalesView, Permission.SalesEdit, Permission.CustomersView]);
        Task<HttpResponseMessage> Post(SaveInvoiceRequest r) => seller.Http.PostAsJsonAsync($"{books.Url}/invoices", r);

        Assert.Equal(HttpStatusCode.OK, (await Post(Document("SalesProforma", books.Customer))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(Document("PurchaseProforma", books.Supplier))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await seller.Http.GetAsync($"{books.Url}/invoices/{purchase}")).StatusCode);
        Assert.DoesNotContain(await (await seller.Http.GetAsync($"{books.Url}/invoices")).Content.ReadFromJsonAsync<List<InvoiceSummaryDto>>() ?? [],
            i => i.Kind.StartsWith("Purchase"));
        Assert.DoesNotContain(await (await seller.Http.GetAsync($"{books.Url}/transactions")).Content.ReadFromJsonAsync<List<TransactionDto>>() ?? [],
            t => t.Type.StartsWith("Purchase"));
        // Somebody else's document, and no right to delete.
        Assert.Equal(HttpStatusCode.Forbidden, (await seller.Http.PutAsJsonAsync($"{books.Url}/invoices/{sale}", Document("SalesInvoice", books.Customer))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await seller.Http.DeleteAsync($"{books.Url}/invoices/{sale}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await seller.Http.GetAsync($"{books.Url}/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await seller.Http.PostAsJsonAsync($"{books.Url}/products", new SaveProductRequest("x", Id: Guid.CreateVersion7()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await seller.Http.PutAsJsonAsync($"{books.Url}/tax", new UpdateTaxRequest(false, 13, null))).StatusCode);
    }

    [PostgresFact]
    public async Task Nobody_can_block_documents_by_taking_the_built_in_account_ids()
    {
        var (books, other) = (await SetUpAsync(), await SetUpAsync());
        SavePartyRequest Squat(BookRole role) => new("Squatter", "Customer", Id: InvoiceRules.AccountId(books.CompanyId, role));

        Assert.Equal(HttpStatusCode.Conflict, (await books.Http.PostAsJsonAsync($"{books.Url}/parties", Squat(BookRole.Sales))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await other.Http.PostAsJsonAsync($"{other.Url}/parties", Squat(BookRole.Sales))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await other.Http.PostAsJsonAsync($"{other.Url}/parties", Squat(BookRole.Vat))).StatusCode);

        await books.SaveAsync(Document("SalesInvoice", books.Customer));
        await books.SaveAsync(Document("SalesInvoice", books.Customer));
        Assert.Equal(2 * 1393.65m, await books.BalanceAsync(books.Customer));
        await books.TrialBalanceIsZeroAsync(api);
        await using var scope = api.Factory.Services.CreateAsyncScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<PostgresDbContext>().Accounts
            .CountAsync(a => a.CompanyId == books.CompanyId && a.Role == BookRole.Sales));
    }

    [PostgresFact]
    public async Task Repeating_a_save_does_not_show_a_document_to_someone_who_lost_the_right_to_it()
    {
        var books = await SetUpAsync();
        var seller = await api.NewUserAsync();
        var member = await ApiFixture.AddMemberAsync(books.Owner, books.CompanyId, seller, "EntryPerson", [Permission.SalesCreate, Permission.SalesView]);
        var request = Document("SalesInvoice", books.Customer);
        Assert.Equal(HttpStatusCode.OK, (await seller.Http.PostAsJsonAsync($"{books.Url}/invoices", request)).StatusCode);

        (await books.Http.PutAsJsonAsync($"{books.Url}/members/{member.MemberId}",
            new UpdateMemberRequest("EntryPerson", [Permission.PurchasesView]))).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Forbidden, (await seller.Http.PostAsJsonAsync($"{books.Url}/invoices", request)).StatusCode);
    }

    [PostgresFact]
    public async Task Products_are_added_once_changed_and_deleted()
    {
        var books = await SetUpAsync();
        var request = new SaveProductRequest("Rice", "bag", 120, 100, Id: Guid.CreateVersion7());
        for (var i = 0; i < 2; i++) (await books.Http.PostAsJsonAsync($"{books.Url}/products", request)).EnsureSuccessStatusCode();
        (await books.Http.PutAsJsonAsync($"{books.Url}/products/{request.Id}", request with { SaleRate = 125 })).EnsureSuccessStatusCode();
        Assert.Equal(125m, Assert.Single(await books.GetAsync<List<ProductDto>>("products")).SaleRate);
        Assert.Equal(HttpStatusCode.BadRequest, (await books.Http.PostAsJsonAsync($"{books.Url}/products",
            new SaveProductRequest("Bad", SaleRate: -1, Id: Guid.CreateVersion7()))).StatusCode);

        var used = await books.SaveAsync(Document("SalesInvoice", books.Customer, [new("Rice", 1, 125, ProductId: request.Id)]));
        Assert.Equal(HttpStatusCode.Conflict, (await books.Http.DeleteAsync($"{books.Url}/products/{request.Id}")).StatusCode); // it moves stock (D68)
        Assert.Equal(HttpStatusCode.NoContent, await books.VoidAsync(used.Summary.Id));
        Assert.Equal(HttpStatusCode.NoContent, (await books.Http.DeleteAsync($"{books.Url}/products/{request.Id}")).StatusCode);
        Assert.Empty(await books.GetAsync<List<ProductDto>>("products"));
        Assert.Equal("Rice", (await books.GetAsync<InvoiceDto>($"invoices/{used.Summary.Id}")).Lines[0].Description);
    }

    [PostgresFact]
    public async Task Files_belong_to_the_document_even_a_proforma()
    {
        var books = await SetUpAsync();
        var proforma = (await books.SaveAsync(Document("PurchaseProforma", books.Supplier))).Summary.Id;
        var bill = (await books.SaveAsync(Document("PurchaseBill", books.Supplier))).Summary.Id;
        for (var i = 0; i < UploadRules.MaxAttachmentsPerEntry; i++) Assert.Equal(HttpStatusCode.Created, (await books.AttachAsync(proforma)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await books.AttachAsync(proforma)).StatusCode);
        Assert.Equal(5, (await books.GetAsync<List<AttachmentDto>>($"attachments?invoiceId={proforma}")).Count);

        var entry = (await books.EntriesAsync())[0];
        Assert.Equal(HttpStatusCode.BadRequest, (await books.AttachAsync(bill, entry.Id)).StatusCode); // two parents
        Assert.Equal(HttpStatusCode.BadRequest, (await books.AttachAsync(null, entry.Id)).StatusCode); // the document's entry
        var file = (await (await books.AttachAsync(bill)).Content.ReadFromJsonAsync<AttachmentDto>())!;

        var line = Assert.Single((await books.GetAsync<LedgerDto>($"parties/{books.Supplier}/ledger")).Lines);
        Assert.Equal(file.Id, Assert.Single(line.Attachments).Id);
        Assert.Equal(HttpStatusCode.OK, (await books.Http.GetAsync($"{books.Url}/attachments/{file.Id}")).StatusCode);

        // The shared statement shows the same one line, and its file.
        var link = (await (await books.Http.PostAsJsonAsync($"{books.Url}/report-links", new CreateReportLinkRequest(books.Supplier, IncludeFiles: true)))
            .Content.ReadFromJsonAsync<CreatedReportLinkDto>())!;
        using var visitor = api.Factory.CreateClient();
        visitor.DefaultRequestHeaders.Add(ReportLinkHeaders.Token, link.ReportUrl[(link.ReportUrl.LastIndexOfAny(['/', '#', '=']) + 1)..]);
        var shared = (await visitor.GetFromJsonAsync<PublicReportDto>("/api/public/report"))!;
        Assert.Equal(file.Id, Assert.Single(Assert.Single(shared.Lines).Files).Id);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"/api/public/report/files/{file.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await books.Http.DeleteAsync($"{books.Url}/attachments/{file.Id}")).StatusCode);
    }

    [PostgresFact]
    public async Task An_older_app_is_told_to_update_only_when_there_is_something_it_cannot_read()
    {
        var books = await SetUpAsync();
        var pull = $"{books.Url}/sync/pull?since=0";
        Assert.Equal(HttpStatusCode.OK, (await books.Http.GetAsync(pull)).StatusCode);

        var saved = await books.SaveAsync(Document("SalesInvoice", books.Customer));

        var old = await books.Http.GetAsync(pull);
        Assert.Equal(HttpStatusCode.UpgradeRequired, old.StatusCode);
        Assert.Contains("Update the app", await old.Content.ReadAsStringAsync());
        var rows = (await books.Http.GetFromJsonAsync<PullResponse>($"{pull}&schema={SyncProtocol.Schema}"))!.Rows;
        var row = Assert.Single(rows, r => r.EntityType == SyncEntityType.Invoice);
        Assert.Equal(2, JsonSerializer.Deserialize<Invoice>(row.Payload)!.Lines.Count);
        Assert.Equal(saved.Summary.Id, row.Id);
    }

    [PostgresFact]
    public async Task A_numbered_document_stays_in_its_fiscal_year()
    {
        var books = await SetUpAsync();
        var saved = await books.SaveAsync(Plain("SalesInvoice", books.Customer, 10));
        var other = await books.SaveAsync(Plain("SalesInvoice", books.Customer, 10) with { Date = Today.AddYears(-1) });
        Assert.EndsWith("-0001", other.Summary.Number); // counted on its own
        Assert.NotEqual(saved.Summary.Number, other.Summary.Number);
        var moved = await books.Http.PutAsJsonAsync($"{books.Url}/invoices/{saved.Summary.Id}",
            Plain("SalesInvoice", books.Customer, 10) with { Date = Today.AddYears(-1) });
        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
    }

    [PostgresFact]
    public async Task Vat_settings_need_a_pan_and_reach_every_client()
    {
        var books = await SetUpAsync();
        var refused = await books.Http.PutAsJsonAsync($"{books.Url}/tax", new UpdateTaxRequest(true, 13, null));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await books.Http.PutAsJsonAsync($"{books.Url}/tax", new UpdateTaxRequest(true, 101, "1"))).StatusCode);
        await books.SetTaxAsync(true, 15.5m);
        var details = (await books.Http.GetFromJsonAsync<CompanyDetails>(books.Url))!;
        Assert.Equal((true, 15.5m, "600000001"), (details.VatRegistered, details.VatRate, details.Pan));
    }

    [PostgresFact]
    public async Task Without_registration_an_old_sale_can_get_its_vat_back_but_never_more()
    {
        var books = await SetUpAsync();
        var sale = (await books.SaveAsync(Document("SalesInvoice", books.Customer))).Summary.Id;
        await books.SetTaxAsync(false, 13);

        var raised = await books.Http.PutAsJsonAsync($"{books.Url}/invoices/{sale}",
            Document("SalesInvoice", books.Customer, [new("Rice", 100, 100, Taxable: true, TaxRate: 13)]));

        Assert.Equal(HttpStatusCode.BadRequest, raised.StatusCode);
        Assert.Equal(1393.65m, await books.BalanceAsync(books.Customer));
        await books.PutAsync(sale, Plain("SalesInvoice", books.Customer, 100));
        await books.PutAsync(sale, Document("SalesInvoice", books.Customer) with { Remarks = "Delivered" });
        Assert.Equal(1393.65m, await books.BalanceAsync(books.Customer));
        await books.TrialBalanceIsZeroAsync(api);
    }

    [PostgresFact]
    public async Task Only_documents_post_to_the_built_in_accounts()
    {
        var books = await SetUpAsync();
        await books.SaveAsync(Document("PurchaseBill", books.Supplier));
        var purchases = (await books.GetAsync<List<CategoryDto>>("categories")).Single(c => c.BuiltIn).Id;
        var request = new CreateTransactionRequest("Expense", Today, 500, books.Cash, purchases, Id: Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.BadRequest, (await books.Http.PostAsJsonAsync($"{books.Url}/transactions", request)).StatusCode);
        Assert.DoesNotContain(await books.EntriesAsync(), e => e.Type == "Expense");

        var sameName = await books.Http.PostAsJsonAsync($"{books.Url}/categories", new SaveCategoryRequest("Purchases", "Expense", Guid.CreateVersion7()));
        Assert.Equal(HttpStatusCode.Conflict, sameName.StatusCode);
        Assert.Contains("is kept for sales and purchase documents", await sameName.Content.ReadAsStringAsync());
    }

    private async Task<Books> SetUpAsync()
    {
        var (owner, companyId) = await api.NewCompanyAsync();
        var url = $"/api/companies/{companyId}";
        async Task<Guid> Party(string name)
        {
            var id = Guid.CreateVersion7();
            (await owner.Http.PostAsJsonAsync($"{url}/parties", new SavePartyRequest(name, name, Address: "Pokhara", Pan: "300000001", Id: id))).EnsureSuccessStatusCode();
            return id;
        }

        var cash = (await owner.Http.GetFromJsonAsync<List<MoneyAccountDto>>($"{url}/accounts"))!.Single(a => a.Name == "Cash").Id;
        var books = new Books(owner, companyId, url, await Party("Customer"), await Party("Supplier"), cash);
        await books.SetTaxAsync(true, 13);
        return books;
    }

    private sealed record Books(ApiFixture.UserClient Owner, Guid CompanyId, string Url, Guid Customer, Guid Supplier, Guid Cash)
    {
        public HttpClient Http => Owner.Http;

        public async Task<T> GetAsync<T>(string path) => (await Http.GetFromJsonAsync<T>($"{Url}/{path}"))!;

        public async Task SetTaxAsync(bool registered, decimal rate) =>
            (await Http.PutAsJsonAsync($"{Url}/tax", new UpdateTaxRequest(registered, rate, "600000001"))).EnsureSuccessStatusCode();

        public async Task<InvoiceDto> SaveAsync(SaveInvoiceRequest request) =>
            await ReadAsync(await Http.PostAsJsonAsync($"{Url}/invoices", request));

        public async Task<InvoiceDto> PutAsync(Guid id, SaveInvoiceRequest request) =>
            await ReadAsync(await Http.PutAsJsonAsync($"{Url}/invoices/{id}", request));

        private static async Task<InvoiceDto> ReadAsync(HttpResponseMessage response)
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<InvoiceDto>())!;
        }

        public async Task<HttpStatusCode> VoidAsync(Guid id) => (await Http.DeleteAsync($"{Url}/invoices/{id}")).StatusCode;

        public Task<List<TransactionDto>> EntriesAsync() => GetAsync<List<TransactionDto>>("transactions");

        public async Task<decimal> BalanceAsync(Guid party) => (await GetAsync<PartyDto>($"parties/{party}")).Balance;

        public async Task<PushItemResult> PushAsync(PushItem item) =>
            Assert.Single((await (await Http.PostAsJsonAsync($"{Url}/sync/push", new PushRequest([item]))).Content.ReadFromJsonAsync<PushResponse>())!.Results);

        public async Task<HttpResponseMessage> AttachAsync(Guid? invoice, Guid? entry = null)
        {
            var file = new ByteArrayContent([0xFF, 0xD8, 0xFF, 1]);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            using var form = new MultipartFormDataContent { { file, "file", "bill.jpg" } };
            if (invoice is { } i) form.Add(new StringContent(i.ToString()), "invoiceId");
            if (entry is { } e) form.Add(new StringContent(e.ToString()), "transactionId");
            return await Http.PostAsync($"{Url}/attachments", form);
        }

        public async Task TrialBalanceIsZeroAsync(ApiFixture api)
        {
            await using var scope = api.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
            var accounts = await db.Accounts.AsNoTracking().Where(a => a.CompanyId == CompanyId).ToListAsync();
            var entries = await db.Transactions.AsNoTracking().Where(t => t.CompanyId == CompanyId).ToListAsync();
            Assert.Equal(0m, Balances.All(accounts, entries).Values.Sum() + Balances.OpeningEquity(accounts));
        }
    }
}
