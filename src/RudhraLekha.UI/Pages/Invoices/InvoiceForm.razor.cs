using System.Globalization;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Pages.Transactions;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Pages.Invoices;

/// <summary>Adds and edits all four kinds of document, and turns a proforma into the real one (?from=).</summary>
public partial class InvoiceForm
{
    private List<PartyDto> _parties = [];
    private List<ProductDto> _products = [];
    private List<InvoiceSummaryDto> _documents = [];
    private List<InvoiceLineDraft> _lines = [];
    private List<InvoiceLineDraft> _sent = [];
    private TransactionAttachments? _files;
    private DateField? _dateField;
    private DateField? _dueDateField;
    private InvoiceSummaryDto? _existing;
    private Guid? _source;
    private bool _uploading;
    private bool _unanswered;

    private InvoiceKind _kind = InvoiceKind.SalesInvoice;
    private bool _vatRegistered;
    private decimal _vatRate;
    private DateOnly _today;
    private PartyDto? _party;
    private DateTime? _date;
    private DateTime? _dueDate;
    private string? _supplierBillNo;
    private bool _percentDiscount = true;
    private decimal? _discount;
    private string? _remarks;

    [Inject] private IInvoiceService Invoices { get; set; } = null!;

    [Inject] private ICompanyApi Companies { get; set; } = null!;

    [Parameter]
    public Guid? InvoiceId { get; set; }

    [SupplyParameterFromQuery(Name = "kind")]
    public string? KindQuery { get; set; }

    /// <summary>The proforma to convert.</summary>
    [SupplyParameterFromQuery(Name = "from")]
    public Guid? FromQuery { get; set; }

    protected override Guid? RecordId => InvoiceId;

    private Guid CurrentCompanyId => Session.CurrentCompany?.CompanyId ?? Guid.Empty;

    private string Title => Loc[IsNew ? "Invoices.New" : "Invoices.EditTitle", Loc[InvoiceLabels.Kind(_kind.ToString())].Value.ToLower(CultureInfo.CurrentCulture)];

    private string CancelHref => InvoiceId is { } id ? InvoiceLabels.Href(id) : _source is { } source ? InvoiceLabels.Href(source) : InvoiceLabels.ListHref(_kind);

    private bool CanSave => _existing is not { Status: "Void" } and not { ConvertedToId: not null }
        && Session.Can(InvoiceRules.PermissionFor(_kind, IsNew ? EntryAction.Create : EntryAction.Edit));

    /// <summary>
    /// A business that isn't VAT registered charges none, but its supplier may. A sale made while it was registered keeps
    /// offering it, also after the VAT was taken off, so that it can be put back.
    /// </summary>
    private bool ShowVat => _vatRegistered || !_kind.IsSale() || _existing is { TaxCeiling: > 0 } || _lines.Any(l => l.Taxable);

    /// <summary>A live bill with the same number from the same supplier. It may be right, so it only warns (D54).</summary>
    private InvoiceSummaryDto? RepeatedBill => _kind != InvoiceKind.PurchaseBill || _party is null || string.IsNullOrWhiteSpace(_supplierBillNo)
        ? null
        : _documents.FirstOrDefault(d => d.Kind == nameof(InvoiceKind.PurchaseBill) && d.Status != "Void" && d.Id != InvoiceId
            && d.PartyId == _party.Id && string.Equals(d.SupplierBillNo, _supplierBillNo.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The party of the document being edited, when this user can't list it. A party taken out on purpose isn't put back.</summary>
    private Guid? UnlistedParty => _existing is { } existing && _parties.All(p => p.Id != existing.PartyId) ? existing.PartyId : null;

    protected override async Task ReadFormAsync(Selection page)
    {
        (_existing, _source, _uploading, _unanswered) = (null, null, false, false);
        _kind = InvoiceChanges.ParseKind(KindQuery) ?? InvoiceKind.SalesInvoice;

        var company = await Companies.GetCompanyAsync(page.CompanyId);
        if (!Loaded(page, company)) return;
        (_vatRegistered, _vatRate) = (company.Value!.VatRegistered, company.Value.VatRate);
        _today = CompanyClock.Today(company.Value.TimeZoneId, TimeProvider.System);

        var parties = await Data.GetPartiesAsync(page.CompanyId);
        if (!Loaded(page, parties)) return;
        _parties = parties.Value!;

        if (Session.Can(Permission.ProductsView))
        {
            var products = await Invoices.GetProductsAsync(page.CompanyId);
            if (!Loaded(page, products)) return;
            _products = products.Value!;
        }

        Reset();
        if ((page.Id ?? FromQuery) is { } id)
        {
            var document = await Invoices.GetInvoiceAsync(page.CompanyId, id);
            if (!Loaded(page, document)) return;
            Show(document.Value!, convert: page.Id is null);
        }

        await LoadBillsAsync(page);
    }

    /// <summary>Only for the warning about a repeated bill, so the form works without it.</summary>
    private async Task LoadBillsAsync(Selection page)
    {
        _documents = [];
        if (_kind != InvoiceKind.PurchaseBill || !Session.Can(Permission.PurchasesView)) return;
        var documents = await Invoices.GetInvoicesAsync(page.CompanyId);
        if (Current == page) _documents = documents.Value ?? [];
    }

    private void Reset()
    {
        _party = null;
        ForgetUnknownName();
        _date = _today.ToDateTime(TimeOnly.MinValue);
        _dueDate = null;
        (_supplierBillNo, _remarks, _discount, _percentDiscount) = (null, null, null, true);
        _lines = [NewLine()];
        _sent = [];
    }

    private void Show(InvoiceDto document, bool convert)
    {
        var summary = document.Summary;
        var kind = InvoiceChanges.ParseKind(summary.Kind)!.Value;
        if (convert)
        {
            _kind = kind.Converted();
            _source = summary.Id;
            // The new document has today's date, so a due date that has passed would be wrong on it.
            _dueDate = summary.DueDate >= _today ? summary.DueDate?.ToDateTime(TimeOnly.MinValue) : null;
        }
        else
        {
            _kind = kind;
            _existing = summary;
            _date = summary.Date.ToDateTime(TimeOnly.MinValue);
            _dueDate = summary.DueDate?.ToDateTime(TimeOnly.MinValue);
        }

        // The party may be one this user can't list; the document still has its name.
        _party = _parties.FirstOrDefault(p => p.Id == summary.PartyId);
        _supplierBillNo = summary.SupplierBillNo;
        _remarks = document.Remarks;
        _discount = document.DiscountValue == 0 ? null : document.DiscountValue;
        _percentDiscount = _discount is null || document.DiscountType == nameof(DiscountType.Percent);
        _lines = [.. document.Lines.Select(InvoiceLineDraft.From)];
    }

    private InvoiceLineDraft NewLine() => new() { Taxable = _vatRegistered, TaxRate = _vatRegistered ? _vatRate : 0 };

    private void AddLine() => _lines.Add(NewLine());

    private void RemoveLine(InvoiceLineDraft line)
    {
        _lines.Remove(line);
        if (_lines.Count == 0) AddLine();
    }

    private Task<IEnumerable<PartyDto>> SearchParties(string? text, CancellationToken cancellationToken)
    {
        var wanted = NewPartyType.ToString();
        List<PartyDto> found = [.. _parties
            .Where(p => string.IsNullOrWhiteSpace(text) || p.Name.Contains(text.Trim(), StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(p => p.PartyType == wanted).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)];
        NoteSearch(text, found.Count > 0);
        return Task.FromResult<IEnumerable<PartyDto>>(found);
    }

    private PartyType NewPartyType => _kind.IsSale() ? PartyType.Customer : PartyType.Supplier;

    private async Task AddPartyAsync()
    {
        if (await AddUnknownPartyAsync(NewPartyType) is not { } party) return;
        _parties = [.. _parties, party];
        _party = party;
        Errors.Remove("partyId");
    }

    private SaveInvoiceRequest Request(IEnumerable<InvoiceLineDraft> lines) => InvoiceChanges.WithTotals(new SaveInvoiceRequest(
        InvoiceId ?? DraftId, _kind.ToString(), ToDate(_date) ?? _today, _party?.Id ?? UnlistedParty ?? Guid.Empty,
        [.. lines.Select(l => l.ToRequest())], null!, InvoiceLineDraft.TypeOf(_percentDiscount), _discount ?? 0,
        ToDate(_dueDate), _supplierBillNo, _remarks, _source));

    /// <summary>The totals of what can be worked out so far; the calculator is the one that saves (D51).</summary>
    private InvoiceTotalsDto Preview => Request(_lines.Where(l => l.Net is not null && !l.IsBlank)).Totals;

    private string? LineError(InvoiceLineDraft line, string field) =>
        _sent.IndexOf(line) is >= 0 and var index ? ErrorOf($"lines[{index}].{field}") : null;

    private SaveInvoiceRequest? ValidatedDraft()
    {
        SaveError = null;
        _sent = _lines.Where(l => !l.IsBlank).ToList();
        var request = Request(_sent);
        Errors = InvoiceChanges.Read(CurrentCompanyId, request, Loc.ForValidation()).Errors;
        if (_party is null && UnlistedParty is not null) Errors.Remove("partyId");
        if (_date is null) Errors["date"] = [Loc["Transactions.Form.DateRequired"]];
        if (_dateField?.IsInvalid == true) Errors["date"] = [Loc["Calendar.InvalidBs"]];
        if (_dueDateField?.IsInvalid == true) Errors["dueDate"] = [Loc["Calendar.InvalidBs"]];
        if (Errors.Count == 0) return request;

        Form?.FocusFirstErrorAfterRender();
        return null;
    }

    private async Task SaveAsync(bool andNew)
    {
        if (!IsLoaded || Current is not { Busy: false } page || _uploading || !CanSave || ValidatedDraft() is not { } request) return;

        page.Busy = true;
        try
        {
            var files = _files;
            var result = page.Id is { } id
                ? await Invoices.UpdateInvoiceAsync(page.CompanyId, id, request)
                : await Invoices.AddInvoiceAsync(page.CompanyId, request);
            if (Current != page) return;
            if (page.Id is null && _unanswered && result.Value is { } first && !InvoiceChanges.Holds(first, request))
            {
                // The first save had arrived after all, so what was corrected since then is an edit of it.
                result = await Invoices.UpdateInvoiceAsync(page.CompanyId, first.Summary.Id, request);
                if (Current != page) return;
            }

            if (!result.Ok)
            {
                _unanswered = true;
                SaveError = result.Error;
                return;
            }

            var saved = result.Value!.Summary;
            Snackbar.Add(Loc["Invoices.Saved", saved.Number ?? Loc[InvoiceLabels.Kind(saved.Kind)]], Severity.Success);
            if (page.Id is null && files is not null)
            {
                await files.UploadStagedAsync(saved.Id);
                if (Current != page) return;
            }

            if (!andNew)
            {
                Navigation.NavigateTo(InvoiceLabels.Href(saved.Id));
                return;
            }

            var date = _date;
            BeginDraft();
            _unanswered = false;
            Reset();
            _date = date;
            await LoadBillsAsync(page);
            if (Current == page) Form?.FocusFirstAfterRender();
        }
        finally
        {
            page.Busy = false;
        }
    }

    private static DateOnly? ToDate(DateTime? date) => date is { } d ? DateOnly.FromDateTime(d) : null;
}
