using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Pages.Invoices;
using RudhraLekha.UI.Pages.Reports;
using RudhraLekha.UI.Pages.Transactions;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

public sealed class InvoiceScreenTests : ComponentTestContext
{
    private static readonly DateOnly Day = new(2026, 12, 1);
    private readonly FakeSession _session = new(calendar: "AD");
    private readonly FakeInvoices _invoices = new();
    private readonly FakeAttachments _files = new();
    private readonly CompanyHandler _company = new();
    private readonly PrintLog _printer = new();
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;
    private readonly IRenderedComponent<MudPopoverProvider> _options;

    public InvoiceScreenTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddTestBooks(_session, _company);
        Services.AddSingleton<IInvoiceService>(_invoices);
        Services.AddSingleton<IAttachmentService>(_files);
        Services.AddSingleton<IDocumentCapture>(new FakeCapture());
        Services.AddSingleton<IPrintService>(_printer);
        Services.AddSingleton<IPlatformInfo>(new Browser());
        _options = Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
    }

    private NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();

    [Fact]
    public async Task A_sale_sends_its_lines_discounts_and_vat_and_drops_blank_lines()
    {
        var page = NewDocument("SalesInvoice");
        ChooseParty(page);
        Line(page, 0, "Rice", quantity: 2, rate: 500);
        page.Find("[data-enter-add]").Click();
        page.Find("[data-enter-add]").Click();
        Line(page, 1, "Delivery", quantity: 1, rate: 200);
        page.FindComponents<DiscountField>().Last().FindComponent<MudNumericField<decimal?>>().Find("input").Change("10");
        await SaveAsync(page);

        var sent = Assert.Single(_invoices.Added);
        Assert.Equal(["Rice", "Delivery"], sent.Lines.Select(l => l.Description));
        Assert.All(sent.Lines, l => Assert.True(l is { Taxable: true, TaxRate: 13m }));
        Assert.Equal((1200m, 120m, 1080m, 140.40m, 1220.40m),
            (sent.Totals.Subtotal, sent.Totals.Discount, sent.Totals.Taxable, sent.Totals.Tax, sent.Totals.Total));
        Assert.EndsWith($"invoices/{sent.Id}", Navigation.Uri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SalesInvoice", "Customer")]
    [InlineData("PurchaseBill", "Supplier")]
    public async Task An_unknown_party_can_be_added_from_its_box_and_is_then_used(string kind, string type)
    {
        var page = NewDocument(kind);
        page.FindAll(".mud-autocomplete input").First().Input(" Ram Store ");
        page.WaitForAssertion(() => Assert.Contains("Ram Store", page.Find("[data-unknown-party]").TextContent, StringComparison.Ordinal));
        await page.Find("[data-unknown-party] button").ClickAsync(new());

        var added = Assert.Single(_company.AddedParties);
        Assert.Equal(("Ram Store", type), (added.Name, added.PartyType));
        page.WaitForAssertion(() => Assert.Equal("Ram Store", page.FindAll(".mud-autocomplete input").First().GetAttribute("value")));

        Line(page, 0, "Rice", quantity: 1, rate: 100);
        await SaveAsync(page);
        Assert.Equal(added.Id, Assert.Single(_invoices.Added).PartyId);
    }

    [Fact]
    public async Task Adding_an_unknown_party_again_after_a_failure_uses_the_same_id()
    {
        _company.FailNextParty = true;
        var page = NewDocument("SalesInvoice");
        page.FindAll(".mud-autocomplete input").First().Input("Ram Store");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-unknown-party] button")));
        await page.Find("[data-unknown-party] button").ClickAsync(new());
        await page.Find("[data-unknown-party] button").ClickAsync(new());

        Assert.Equal(2, _company.AddedParties.Count);
        Assert.NotNull(_company.AddedParties[0].Id);
        Assert.Equal(_company.AddedParties[0].Id, _company.AddedParties[1].Id);
    }

    [Fact]
    public async Task A_party_added_too_late_does_not_end_up_in_the_next_document()
    {
        _company.HoldParty = new();
        var page = NewDocument("SalesInvoice");
        page.FindAll(".mud-autocomplete input").First().Input("Ram Store");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-unknown-party] button")));
        var adding = page.Find("[data-unknown-party] button").ClickAsync(new());
        page.WaitForAssertion(() => Assert.Single(_company.AddedParties));

        Navigation.NavigateTo("invoices/new?kind=PurchaseBill");
        page.Render();
        _company.HoldParty.SetResult();
        await adding;

        Assert.NotEqual("Ram Store", page.FindAll(".mud-autocomplete input").First().GetAttribute("value"));
        Assert.Empty(page.FindAll("[data-unknown-party]"));
    }

    [Fact]
    public async Task An_error_names_the_line_it_belongs_to_and_nothing_is_sent()
    {
        var page = NewDocument("SalesInvoice");
        ChooseParty(page);
        page.Find("[data-enter-add]").Click();
        Line(page, 1, "Rice", quantity: 0, rate: 500);
        await SaveAsync(page);

        Assert.Empty(_invoices.Added);
        var lines = page.FindAll(".invoice-line");
        Assert.Empty(lines[0].QuerySelectorAll(".mud-input-error"));
        Assert.NotEmpty(lines[1].QuerySelectorAll(".mud-input-error"));
    }

    [Fact]
    public void A_product_fills_in_the_rate_for_a_purchase()
    {
        var product = new ProductDto(Guid.CreateVersion7(), "Dal", "kg", 150, 120, false, true);
        _invoices.Products.Add(product);
        var page = NewDocument("PurchaseBill");
        Describe(page, 0, "dal");

        var line = page.FindComponent<InvoiceLineEditor>().Instance.Line;
        Assert.Equal((product.Id, "kg", 120m, false), (line.ProductId!.Value, line.Unit, line.Rate!.Value, line.Taxable));
    }

    [Theory]
    [InlineData("SalesInvoice", 0)]
    [InlineData("PurchaseBill", 1)]
    public void Without_vat_registration_only_a_purchase_offers_vat(string kind, int boxes)
    {
        _company.VatRegistered = false;
        Assert.Equal(boxes, NewDocument(kind).FindAll(".line-vat").Count);
    }

    [Fact]
    public void An_old_sale_whose_vat_was_taken_off_still_offers_it_after_registration_ended()
    {
        _company.VatRegistered = false;
        var saved = FakeInvoices.Document(Request("SalesInvoice", taxed: false));
        _invoices.Saved.Add(saved with { Summary = saved.Summary with { TaxCeiling = 13 } });

        var page = Render<InvoiceForm>(p => p.Add(c => c.InvoiceId, saved.Summary.Id));

        page.WaitForAssertion(() => Assert.Single(page.FindAll(".line-vat")));
    }

    [Fact]
    public async Task A_repeated_supplier_bill_warns_but_can_be_saved()
    {
        _invoices.Saved.Add(FakeInvoices.Document(Request("PurchaseBill") with { SupplierBillNo = "A-7" }));
        var page = NewDocument("PurchaseBill");
        ChooseParty(page);
        page.FindAll("label").First(l => l.TextContent.Contains("Supplier's bill", StringComparison.Ordinal)).Closest(".mud-input-control")!
            .QuerySelector("input")!.Change("a-7");
        page.WaitForAssertion(() => Assert.Single(page.FindAll("[data-repeated-bill]")));

        Line(page, 0, "Rice", 1, 100);
        await SaveAsync(page);
        Assert.Single(_invoices.Added);
    }

    [Fact]
    public async Task A_failed_save_keeps_the_form_and_its_id_and_uploads_files_once()
    {
        var page = NewDocument("SalesInvoice");
        ChooseParty(page);
        Line(page, 0, "Rice", 1, 100);
        page.FindComponents<InputFile>()[0].UploadFiles(InputFileContent.CreateFromBinary([1], "bill.pdf", contentType: "application/pdf"));
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".attachment-row")));

        _invoices.FailNext = true;
        await SaveAsync(page);
        Assert.Contains("No connection.", page.Markup, StringComparison.Ordinal);
        Assert.Empty(_files.Uploads);
        await SaveAsync(page);

        Assert.Equal(_invoices.Added[0].Id, _invoices.Added[1].Id);
        Assert.Equal(_invoices.Added[0].Id, Assert.Single(_files.Uploads).Entry);
        Assert.Equal(_invoices.Added[0].Id, Assert.Single(_files.Saved).InvoiceId);
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(150, 1)]
    public async Task A_correction_after_a_lost_reply_is_saved_as_an_edit(int secondRate, int edits)
    {
        var page = NewDocument("SalesInvoice");
        ChooseParty(page);
        Line(page, 0, "Rice", 1, 100);
        _invoices.LoseReply = true;
        await SaveAsync(page);
        Line(page, 0, "Rice", 1, secondRate);
        await SaveAsync(page);

        Assert.Equal(edits, _invoices.Updated.Count);
        Assert.All(_invoices.Updated, u => Assert.Equal((_invoices.Added[0].Id, 150m), (u.Id, u.Lines[0].Rate)));
    }

    [Fact]
    public async Task Taking_out_the_party_of_a_saved_document_asks_for_another()
    {
        var saved = FakeInvoices.Document(Request("SalesInvoice", _company.Party));
        _invoices.Saved.Add(saved);
        var page = Render<InvoiceForm>(p => p.Add(c => c.InvoiceId, saved.Summary.Id));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        await page.InvokeAsync(() => page.FindComponent<MudAutocomplete<PartyDto>>().Instance.ValueChanged.InvokeAsync(null));
        await SaveAsync(page);

        Assert.Empty(_invoices.Updated);
        Assert.NotEmpty(page.FindAll(".mud-input-error"));
    }

    [Fact]
    public void A_converted_proforma_cannot_be_opened_for_editing()
    {
        var saved = FakeInvoices.Document(Request("SalesProforma", _company.Party), "PRO-1");
        _invoices.Saved.Add(saved with { Summary = saved.Summary with { ConvertedToId = Guid.CreateVersion7() } });
        var page = Render<InvoiceForm>(p => p.Add(c => c.InvoiceId, saved.Summary.Id));

        page.WaitForAssertion(() => Assert.Contains("has been converted", page.Markup, StringComparison.Ordinal));
        Assert.Empty(page.FindAll("[data-enter-save]"));
    }

    [Fact]
    public void A_business_outside_vat_adds_none_when_it_picks_a_taxable_product()
    {
        _company.VatRegistered = false;
        _invoices.Products.Add(new ProductDto(Guid.CreateVersion7(), "Dal", "kg", 150, 120, true, true));
        var page = NewDocument("PurchaseBill");
        Describe(page, 0, "dal");

        var line = page.FindComponent<InvoiceLineEditor>().Instance.Line;
        Assert.Equal((120m, false), (line.Rate!.Value, line.Taxable));
    }

    [Fact]
    public async Task Converting_a_proforma_copies_it_and_keeps_the_link()
    {
        var proforma = FakeInvoices.Document(Request("SalesProforma", _company.Party), "PRO-1");
        _invoices.Saved.Add(proforma);
        Navigation.NavigateTo($"invoices/new?kind=SalesInvoice&from={proforma.Summary.Id}");
        var page = Render<InvoiceForm>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        await SaveAsync(page);

        var sent = Assert.Single(_invoices.Added);
        Assert.Equal(("SalesInvoice", proforma.Summary.Id), (sent.Kind, sent.SourceInvoiceId!.Value));
        Assert.NotEqual(proforma.Summary.Id, sent.Id);
        Assert.Equal(113m, sent.Totals.Total);
    }

    [Fact]
    public async Task Voiding_asks_first()
    {
        var saved = FakeInvoices.Document(Request("SalesInvoice"));
        _invoices.Saved.Add(saved);
        var page = Render<InvoiceDetail>(p => p.Add(c => c.InvoiceId, saved.Summary.Id));
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".invoice-void-button")));

        var pending = page.Find(".invoice-void-button").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.NotEmpty(_dialogs.FindAll(".mud-dialog-actions button")));
        Assert.Empty(_invoices.Voided);
        _dialogs.FindAll(".mud-dialog-actions button").Last().Click();
        await pending;
        Assert.Equal([saved.Summary.Id], _invoices.Voided);
    }

    [Fact]
    public void A_converted_proforma_is_closed()
    {
        var saved = FakeInvoices.Document(Request("SalesProforma"), "PRO-1");
        var target = Guid.CreateVersion7();
        _invoices.Saved.Add(saved with { Summary = saved.Summary with { ConvertedToId = target, ConvertedToNumber = "INV-9" } });
        var page = Render<InvoiceDetail>(p => p.Add(c => c.InvoiceId, saved.Summary.Id));

        page.WaitForAssertion(() => Assert.Contains("INV-9", page.Markup, StringComparison.Ordinal));
        Assert.Empty(page.FindAll(".invoice-void-button, .invoice-convert, a[href$='/edit']"));
    }

    [Theory]
    [InlineData("SalesInvoice", true, "INV-1", "Posted", "Tax Invoice", null)]
    [InlineData("SalesInvoice", false, "INV-1", "Posted", "Invoice", null)]
    [InlineData("PurchaseBill", true, "PB-1", "Void", "Purchase Bill", "Void")]
    [InlineData("SalesProforma", true, "PRO-1", "Posted", "Proforma Invoice", null)]
    [InlineData("PurchaseProforma", true, null, "Posted", "Proforma Invoice", "Provisional")]
    public void The_print_has_the_right_title_and_mark(string kind, bool taxed, string? number, string status, string title, string? mark)
    {
        var saved = FakeInvoices.Document(Request(kind, taxed: taxed), number, status);
        _invoices.Saved.Add(saved);
        var page = Render<InvoicePrint>(p => p.Add(c => c.InvoiceId, saved.Summary.Id));
        page.WaitForAssertion(() => Assert.Equal(title, page.Find(".sheet h1").TextContent));

        Assert.Equal(mark, page.FindAll(".sheet-mark").SingleOrDefault()?.TextContent);
        Assert.Equal(kind.EndsWith("Proforma", StringComparison.Ordinal), page.Markup.Contains("This is not a tax invoice.", StringComparison.Ordinal));
        Assert.Contains("600000001", page.Find(".sheet-company").TextContent, StringComparison.Ordinal);
        Assert.Contains("300000001", page.Find(".sheet-parties").TextContent, StringComparison.Ordinal);

        page.Find(".invoice-print").Click();
        Assert.Single(_printer.Titles);
    }

    [Fact]
    public void The_list_of_entries_shows_a_document_once_and_opens_it()
    {
        var document = Guid.CreateVersion7();
        TransactionDto Entry(string type, decimal amount) => new(Guid.CreateVersion7(), Guid.Empty, type, "INV-1", Day, amount,
            Guid.Empty, Guid.Empty, null, null, null, "Posted", Guid.Empty, DateTime.UtcNow, InvoiceId: document);
        var plain = Entry("PaymentIn", 5) with { InvoiceId = null };

        var rows = DocumentEntries.Fold([Entry("Sale", 100), Entry("SaleTax", 13), plain]);

        Assert.Equal([113m, 5m], rows.Select(r => r.Amount));
        Assert.Equal([$"invoices/{document}", $"transactions/{plain.Id}/edit"], rows.Select(DocumentEntries.Href));
    }

    [Fact]
    public void A_register_lists_void_numbers_without_counting_them()
    {
        _invoices.Saved.AddRange([FakeInvoices.Document(Request("SalesInvoice"), "INV-1"), FakeInvoices.Document(Request("SalesInvoice"), "INV-2", "Void"),
            FakeInvoices.Document(Request("SalesProforma"), "PRO-1"), FakeInvoices.Document(Request("PurchaseBill"), "PB-1")]);
        Navigation.NavigateTo("reports/sales-register");
        var page = Render<RegisterReport>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindComponents<ReportHeader>()));
        page.InvokeAsync(() => page.FindComponent<ReportHeader>().Instance.PeriodChanged.InvokeAsync((PeriodPreset.AllTime, ReportRange.All)));

        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("tbody tr").Count));
        Assert.Contains("(Void)", page.FindAll("tbody tr")[1].TextContent, StringComparison.Ordinal);
        Assert.Equal(["100.00", "0.00", "13.00", "113.00"], page.FindAll("tfoot th.text-right").Select(c => c.TextContent));
    }

    [Fact]
    public void The_vat_summary_nets_sales_against_purchases()
    {
        _invoices.Saved.AddRange([FakeInvoices.Document(Request("SalesInvoice"), "INV-1"), FakeInvoices.Document(Request("SalesInvoice"), "INV-2"),
            FakeInvoices.Document(Request("PurchaseBill"), "PB-1")]);
        Navigation.NavigateTo("reports/vat");
        var page = Render<VatReport>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindComponents<ReportHeader>()));
        page.InvokeAsync(() => page.FindComponent<ReportHeader>().Instance.PeriodChanged.InvokeAsync((PeriodPreset.AllTime, ReportRange.All)));

        page.WaitForAssertion(() => Assert.Equal(["26.00", "13.00", "13.00"], page.FindAll("tbody tr").Select(r => r.Children.Last().TextContent)));
        Assert.Contains("Net VAT to pay", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Paper_shows_the_vat_of_each_rate()
    {
        var request = InvoiceChanges.WithTotals(new SaveInvoiceRequest(Guid.CreateVersion7(), "SalesInvoice", Day, _company.Party,
            [new("Rice", 1, 100, Taxable: true, TaxRate: 13), new("Tea", 1, 200, Taxable: true, TaxRate: 10)], null!));
        _invoices.Saved.Add(FakeInvoices.Document(request));
        var page = Render<InvoicePrint>(p => p.Add(x => x.InvoiceId, request.Id));

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".invoice-totals")));
        var totals = page.FindAll(".invoice-totals > div").Select(d => (d.Children[0].TextContent, d.Children[1].TextContent)).ToList();
        Assert.Contains(("VAT 13%", "13.00"), totals);
        Assert.Contains(("VAT 10%", "20.00"), totals);
    }

    [Fact]
    public void The_purchase_register_marks_vat_that_cannot_be_claimed()
    {
        var bill = FakeInvoices.Document(Request("PurchaseBill"), "PB-1");
        _invoices.Saved.AddRange([bill with { Summary = bill.Summary with { TaxClaimable = false } }, FakeInvoices.Document(Request("PurchaseBill"), "PB-2")]);
        Navigation.NavigateTo("reports/purchase-register");
        var page = Render<RegisterReport>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindComponents<ReportHeader>()));
        page.InvokeAsync(() => page.FindComponent<ReportHeader>().Instance.PeriodChanged.InvokeAsync((PeriodPreset.AllTime, ReportRange.All)));

        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("tbody tr").Count));
        Assert.Equal(["13.00*", "13.00"], page.FindAll("tbody tr").Select(r => r.Children[^2].TextContent));
        Assert.Contains("* VAT that can&#39;t be claimed: Rs. 13.00", page.Markup.Replace("'", "&#39;"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SalesInvoice", "Posted", false, "print,edit,void")]
    [InlineData("PurchaseBill", "Posted", false, "print,edit,void")]
    [InlineData("SalesInvoice", "Void", false, "print")]
    [InlineData("SalesProforma", "Posted", false, "convert,edit,void")]
    [InlineData("SalesProforma", "Posted", true, "print")]
    public void A_row_offers_what_its_document_allows_and_hides_it_until_swiped(string kind, string status, bool converted, string actions)
    {
        var saved = AddDocument(kind, status, converted);
        var row = Assert.Single(ShowList(kind).FindAll("[data-swipe-row]"));

        Assert.True(row.QuerySelector("[data-swipe-actions]")!.HasAttribute("inert"));
        Assert.Equal(actions.Split(',').Select(a => a switch
        {
            "convert" => $"invoices/new?kind=SalesInvoice&from={saved.Id}",
            "void" => "button",
            _ => $"invoices/{saved.Id}/{a}",
        }), row.QuerySelectorAll(".swipe-action").Select(a => a.GetAttribute("href") ?? "button"));
    }

    [Theory]
    [InlineData(Permission.SalesDelete, 2, 0)]
    [InlineData(Permission.SalesEdit, 1, 1)]
    public void Row_actions_follow_the_users_permissions(string denied, int links, int voids)
    {
        _session.Denied.Add(denied);
        AddDocument("SalesInvoice");
        var page = ShowList("SalesInvoice");

        Assert.Equal((links, voids), (page.FindAll("a.swipe-action").Count, page.FindAll(".swipe-action.danger").Count));
    }

    [Fact]
    public async Task Voiding_from_the_list_names_the_document_and_marks_its_row()
    {
        var saved = AddDocument("SalesInvoice");
        var page = ShowList("SalesInvoice");

        await AnswerVoidAsync(page, "Cancel");
        Assert.Empty(_invoices.Voided);
        await AnswerVoidAsync(page, "Void");

        Assert.Equal([saved.Id], _invoices.Voided);
        Assert.Single(page.FindAll(".invoice-void"));
        Assert.Empty(page.FindAll(".swipe-action.danger"));
    }

    [Fact]
    public async Task Switching_company_while_the_question_is_open_voids_nothing()
    {
        AddDocument("SalesInvoice");
        var page = ShowList("SalesInvoice");

        var voiding = page.Find(".swipe-action.danger").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Equal(2, _dialogs.FindAll(".mud-message-box button").Count));
        await _session.SelectCompanyAsync(Guid.CreateVersion7());
        await _dialogs.FindAll(".mud-message-box button").Single(b => b.TextContent.Contains("Void")).ClickAsync(new());
        await voiding;

        Assert.Empty(_invoices.Voided);
    }

    private async Task AnswerVoidAsync(IRenderedComponent<InvoiceList> page, string answer)
    {
        var voiding = page.Find(".swipe-action.danger").ClickAsync(new());
        _dialogs.WaitForAssertion(() => Assert.Contains("INV-2083/84-0001", _dialogs.Find(".mud-message-box strong").TextContent, StringComparison.Ordinal));
        await _dialogs.FindAll(".mud-message-box button").Single(b => b.TextContent.Contains(answer)).ClickAsync(new());
        await voiding;
    }

    private InvoiceSummaryDto AddDocument(string kind, string status = "Posted", bool converted = false)
    {
        var document = FakeInvoices.Document(Request(kind), status: status);
        document = document with { Summary = document.Summary with { ConvertedToId = converted ? Guid.CreateVersion7() : null } };
        _invoices.Saved.Add(document);
        return document.Summary;
    }

    private IRenderedComponent<InvoiceList> ShowList(string kind)
    {
        Navigation.NavigateTo(kind switch { "PurchaseBill" => "purchases", "SalesProforma" => "sales?tab=proforma", _ => "sales" });
        var page = Render<InvoiceList>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".row-item")));
        return page;
    }

    private IRenderedComponent<InvoiceForm> NewDocument(string kind)
    {
        Navigation.NavigateTo($"invoices/new?kind={kind}");
        var page = Render<InvoiceForm>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-enter-save]")));
        return page;
    }

    private void ChooseParty(IRenderedComponent<InvoiceForm> page)
    {
        page.FindAll(".mud-autocomplete input").First().Input("Buyer");
        _options.WaitForAssertion(() => Assert.Contains("Buyer", _options.Markup, StringComparison.Ordinal));
        _options.FindAll(".mud-list-item").First(i => i.TextContent.Contains("Buyer", StringComparison.Ordinal)).Click();
        _options.WaitForAssertion(() => Assert.Empty(_options.FindAll(".mud-list-item"))); // the list closing renders the form again
    }

    private static void Line(IRenderedComponent<InvoiceForm> page, int index, string item, decimal quantity, decimal rate)
    {
        Describe(page, index, item);
        page.FindAll(".line-quantity input")[index].Change(quantity.ToString(System.Globalization.CultureInfo.InvariantCulture));
        page.FindAll(".line-rate input")[index].Change(rate.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static void Describe(IRenderedComponent<InvoiceForm> page, int index, string item)
    {
        page.WaitForAssertion(() => Assert.True(page.FindAll(".line-item input").Count > index));
        page.FindAll(".line-item input")[index].Input(item);
        page.WaitForAssertion(() => Assert.Equal(item, page.FindComponents<InvoiceLineEditor>()[index].Instance.Line.Description));
    }

    private static Task SaveAsync(IRenderedComponent<InvoiceForm> page) => page.Find("[data-enter-save]").ClickAsync(new());

    private SaveInvoiceRequest Request(string kind, Guid? party = null, bool taxed = true) => InvoiceChanges.WithTotals(new SaveInvoiceRequest(
        Guid.CreateVersion7(), kind, Day, party ?? _company.Party, [new("Rice", 1, 100, "kg", Taxable: taxed, TaxRate: taxed ? 13 : 0)], null!));

    private sealed class Browser : IPlatformInfo
    {
        public string FormFactor => "Desktop";
        public string Platform => "Web";
    }

    private sealed class PrintLog : IPrintService
    {
        public List<string> Titles { get; } = [];

        public Task PrintAsync(string title, bool landscape = false)
        {
            Titles.Add(title);
            return Task.CompletedTask;
        }
    }

    private sealed class CompanyHandler : HttpMessageHandler
    {
        public Guid Party { get; } = Guid.CreateVersion7();
        public bool VatRegistered { get; set; } = true;
        public bool FailNextParty { get; set; }
        public TaskCompletionSource? HoldParty { get; set; }
        public List<SavePartyRequest> AddedParties { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/');
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("parties", parts[4]);
                var party = (await request.Content!.ReadFromJsonAsync<SavePartyRequest>(cancellationToken))!;
                AddedParties.Add(party);
                if (HoldParty is { } hold) await hold.Task;
                if (FailNextParty)
                {
                    FailNextParty = false;
                    throw new HttpRequestException("Reply lost");
                }

                return Json(new PartyDto(party.Id!.Value, party.Name, party.PartyType, null, null, null, null, null, null, 0, "ToReceive", null, 0, DateTime.UtcNow));
            }

            HttpResponseMessage response = parts.Length == 4
                ? Json(new CompanyDetails(Guid.Parse(parts[3]), "Himalaya Traders", "9800000000", null, "Pokhara", "600000001",
                    "AD", "NPR", "Asia/Kathmandu", 4, VatRegistered: VatRegistered))
                : parts[4] == "parties"
                    ? Json<PartyDto[]>([new(Party, "Buyer", "Customer", null, null, null, null, null, null, 0, "ToReceive", null, 0, DateTime.UtcNow)])
                    : new(HttpStatusCode.NotFound);
            return response;
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
