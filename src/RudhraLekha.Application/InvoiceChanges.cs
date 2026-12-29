using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>Turns a document request into a checked, calculated document. Shared by the form, the device and the server.</summary>
public static class InvoiceChanges
{
    /// <summary>What the calculator needs from a request; also used for the live totals on the form.</summary>
    public static InvoiceCalculation Calculate(SaveInvoiceRequest r) => InvoiceMath.Calculate(
        [.. r.Lines.Select(l => new InvoiceLineInput(
            l.Quantity, l.Rate, new(ParseDiscount(l.DiscountType) ?? DiscountType.Amount, l.DiscountValue), l.Taxable, l.TaxRate))],
        new(ParseDiscount(r.DiscountType) ?? DiscountType.Amount, r.DiscountValue));

    /// <summary>The request with the totals the user is about to confirm.</summary>
    public static SaveInvoiceRequest WithTotals(SaveInvoiceRequest r) => r with { Totals = Totals(Calculate(r).Totals) };

    public static InvoiceKind? ParseKind(string? value) =>
        Enum.GetValues<InvoiceKind>().Cast<InvoiceKind?>().FirstOrDefault(k => k.ToString() == value);

    private static DiscountType? ParseDiscount(string? value) =>
        Enum.GetValues<DiscountType>().Cast<DiscountType?>().FirstOrDefault(k => k.ToString() == value);

    /// <summary>
    /// The document as it would be saved, or the errors by field ("partyId", "lines[2].quantity", …). The party's
    /// details, number and VAT treatment are filled in where the books are read.
    /// </summary>
    public static (Invoice? Draft, Dictionary<string, string[]> Errors) Read(
        Guid companyId, SaveInvoiceRequest r, ValidationText? text = null)
    {
        text ??= MasterValidation.English;
        var errors = new Dictionary<string, string[]>();
        var kind = ParseKind(r.Kind);
        if (kind is null) errors["kind"] = ["Choose a kind of document."];
        if (r.PartyId == Guid.Empty) errors["partyId"] = [text("Validation.Invoice.Party")];
        if (r.DueDate < r.Date) errors["dueDate"] = [text("Validation.Invoice.DueDate")];
        if (ParseDiscount(r.DiscountType) is null) errors["discount"] = [text("Validation.Invoice.Discount")];
        MasterValidation.Optional(errors, text, "remarks", r.Remarks, BookFieldLimits.Remarks, "Remarks");
        MasterValidation.Optional(errors, text, "supplierBillNo", r.SupplierBillNo, BookFieldLimits.SupplierBillNo, "SupplierBillNo");
        if (r.Lines is null || r.Lines.Any(l => l is null))
        {
            errors["lines"] = [text("Validation.Invoice.NoLines")];
            return (null, errors);
        }

        for (var i = 0; i < Math.Min(r.Lines.Count, InvoiceMath.MaxLines); i++)
        {
            var line = r.Lines[i];
            MasterValidation.Required(errors, text, $"lines[{i}].description", line.Description, BookFieldLimits.LineDescription, "Description");
            MasterValidation.Optional(errors, text, $"lines[{i}].unit", line.Unit, BookFieldLimits.ProductUnit, "Unit");
            if (ParseDiscount(line.DiscountType) is null) errors[$"lines[{i}].discount"] = [text("Validation.Invoice.Discount")];
        }

        var calculation = Calculate(r);
        foreach (var problem in calculation.Problems)
        {
            errors.TryAdd(Field(problem), [Message(problem.Kind, text)]);
        }

        if (errors.Count > 0) return (null, errors);
        if (r.Totals is null || Totals(calculation.Totals) != r.Totals)
        {
            return (null, new() { ["totals"] = [text("Validation.Invoice.Totals")] });
        }

        return (Build(companyId, kind!.Value, r, calculation), errors);
    }

    private static Invoice Build(Guid companyId, InvoiceKind kind, SaveInvoiceRequest r, InvoiceCalculation calculation)
    {
        var totals = calculation.Totals;
        return new Invoice
        {
            Id = r.Id,
            CompanyId = companyId,
            Kind = kind,
            Date = r.Date,
            DueDate = r.DueDate,
            PartyId = r.PartyId,
            PartyName = string.Empty,
            SupplierBillNo = kind.IsSale() ? null : MasterValidation.Clean(r.SupplierBillNo),
            Remarks = MasterValidation.Clean(r.Remarks),
            DiscountType = ParseDiscount(r.DiscountType)!.Value,
            DiscountValue = r.DiscountValue,
            Subtotal = totals.Subtotal,
            DiscountAmount = totals.Discount,
            TaxableAmount = totals.Taxable,
            ExemptAmount = totals.Exempt,
            TaxAmount = totals.Tax,
            Total = totals.Total,
            SourceInvoiceId = r.SourceInvoiceId,
            Lines = r.Lines.Select((l, i) => new InvoiceLine
            {
                InvoiceId = r.Id,
                LineNo = i + 1,
                ProductId = l.ProductId,
                Description = l.Description.Trim(),
                Quantity = l.Quantity,
                Unit = MasterValidation.Clean(l.Unit),
                Rate = l.Rate,
                DiscountType = ParseDiscount(l.DiscountType)!.Value,
                DiscountValue = l.DiscountValue,
                Taxable = l.Taxable,
                TaxRate = l.TaxRate,
                Gross = calculation.Lines[i].Gross,
                DiscountAmount = calculation.Lines[i].Discount,
                Net = calculation.Lines[i].Net,
                BillDiscount = calculation.Lines[i].BillDiscount,
            }).ToList(),
        };
    }

    /// <summary>
    /// Whether a saved document is what was sent. It isn't when the reply to an earlier save was lost: sending that
    /// document again, corrected, returns the first one.
    /// </summary>
    public static bool Holds(InvoiceDto saved, SaveInvoiceRequest sent) =>
        (saved.Summary.Date, saved.Summary.DueDate, saved.Summary.PartyId, Text(saved.Summary.SupplierBillNo), Text(saved.Remarks), saved.Summary.Totals)
            == (sent.Date, sent.DueDate, sent.PartyId, Text(sent.SupplierBillNo), Text(sent.Remarks), sent.Totals)
        && (saved.DiscountType, saved.DiscountValue) == (sent.DiscountType, sent.DiscountValue)
        && saved.Lines.Select(l => (l.ProductId, Text(l.Description), l.Quantity, Text(l.Unit), l.Rate, l.Taxable, l.TaxRate, l.DiscountType, l.DiscountValue))
            .SequenceEqual(sent.Lines.Select(l => (l.ProductId, Text(l.Description), l.Quantity, Text(l.Unit), l.Rate, l.Taxable, l.TaxRate, l.DiscountType, l.DiscountValue)));

    private static string Text(string? value) => value?.Trim() ?? string.Empty;

    /// <summary>
    /// Whether saving <paramref name="draft"/> would change nothing the user can enter: a repeated push. The product link
    /// counts, because it moves stock (D70), so links the books don't know must be dropped from the draft first.
    /// </summary>
    public static bool SameContent(Invoice saved, Invoice draft) =>
        saved.Kind == draft.Kind && saved.Date == draft.Date && saved.DueDate == draft.DueDate && saved.PartyId == draft.PartyId
        && saved.SupplierBillNo == draft.SupplierBillNo && saved.Remarks == draft.Remarks
        && saved.DiscountType == draft.DiscountType && saved.DiscountValue == draft.DiscountValue && saved.Totals == draft.Totals
        && saved.Lines.OrderBy(l => l.LineNo).Select(Content).SequenceEqual(draft.Lines.OrderBy(l => l.LineNo).Select(Content));

    private static object Content(InvoiceLine l) =>
        (l.ProductId, l.Description, l.Quantity, l.Unit, l.Rate, l.DiscountType, l.DiscountValue, l.Taxable, l.TaxRate);

    /// <summary>The request that would save this document as it is, for the outbox, backups and editing.</summary>
    public static SaveInvoiceRequest ToRequest(Invoice i) => new(
        i.Id, i.Kind.ToString(), i.Date, i.PartyId,
        [.. i.Lines.OrderBy(l => l.LineNo).Select(l => new InvoiceLineRequest(
            l.Description, l.Quantity, l.Rate, l.Unit, l.DiscountType.ToString(), l.DiscountValue, l.Taxable, l.TaxRate, l.ProductId))],
        Totals(i.Totals), i.DiscountType.ToString(), i.DiscountValue, i.DueDate, i.SupplierBillNo, i.Remarks, i.SourceInvoiceId);

    public static InvoiceTotalsDto Totals(InvoiceTotals t) => new(t.Subtotal, t.Discount, t.Taxable, t.Exempt, t.Tax, t.Total);

    public static InvoiceSummaryDto Summary(Invoice i, (Guid Id, string? Number)? convertedTo) => new(
        i.Id, i.Kind.ToString(), i.Number, i.Date, i.DueDate, i.PartyId, i.PartyName, i.PartyPan, i.SupplierBillNo,
        Totals(i.Totals), i.TaxClaimable, i.Status.ToString(), convertedTo?.Id, convertedTo?.Number,
        i.CreatedBy ?? Guid.Empty, i.CreatedAtUtc, i.Kind.IsSale() ? i.TaxCeiling : 0);

    public static InvoiceDto Dto(Invoice i, (Guid Id, string? Number)? convertedTo) => new(
        Summary(i, convertedTo), i.PartyAddress, i.Remarks, i.DiscountType.ToString(), i.DiscountValue, i.SourceInvoiceId,
        [.. i.Lines.OrderBy(l => l.LineNo).Select(l => new InvoiceLineDto(
            l.ProductId, l.Description, l.Quantity, l.Unit, l.Rate, l.DiscountType.ToString(), l.DiscountValue, l.Taxable, l.TaxRate,
            l.Gross, l.DiscountAmount, l.Net, l.BillDiscount))]);

    private static string Field(InvoiceProblem p)
    {
        var name = p.Kind switch
        {
            InvoiceProblemKind.Quantity => "quantity",
            InvoiceProblemKind.Rate => "rate",
            InvoiceProblemKind.LineDiscount or InvoiceProblemKind.BillDiscount => "discount",
            InvoiceProblemKind.TaxRate => "taxRate",
            InvoiceProblemKind.TooLarge when p.Line is not null => "rate",
            InvoiceProblemKind.NoLines or InvoiceProblemKind.TooManyLines => "lines",
            _ => "total",
        };
        return p.Line is { } line ? $"lines[{line}].{name}" : name;
    }

    private static string Message(InvoiceProblemKind kind, ValidationText text) => kind switch
    {
        InvoiceProblemKind.NoLines => text("Validation.Invoice.NoLines"),
        InvoiceProblemKind.TooManyLines => text("Validation.Invoice.TooManyLines", InvoiceMath.MaxLines),
        InvoiceProblemKind.Quantity => text("Validation.Invoice.Quantity"),
        InvoiceProblemKind.Rate => text("Validation.Invoice.Rate"),
        InvoiceProblemKind.TaxRate => text("Validation.Invoice.TaxRate"),
        InvoiceProblemKind.TooLarge => text("Validation.Invoice.TooLarge"),
        InvoiceProblemKind.Total => text("Validation.Invoice.Total"),
        _ => text("Validation.Invoice.Discount"),
    };
}

public static class ProductChanges
{
    /// <param name="today">The company's today, to refuse an opening stock in the future. Null skips that check.</param>
    public static Dictionary<string, string[]> Validate(SaveProductRequest r, ValidationText? text = null, DateOnly? today = null)
    {
        text ??= MasterValidation.English;
        var errors = new Dictionary<string, string[]>();
        MasterValidation.Required(errors, text, "name", r.Name, BookFieldLimits.Name, "Name");
        MasterValidation.Optional(errors, text, "unit", r.Unit, BookFieldLimits.ProductUnit, "Unit");
        if (!IsRate(r.SaleRate)) errors["saleRate"] = [text("Validation.Invoice.Rate")];
        if (!IsRate(r.PurchaseRate)) errors["purchaseRate"] = [text("Validation.Invoice.Rate")];
        if (r.TrackStock is null) return errors;

        if (r.OpeningQuantity is < 0 or > InvoiceMath.MaxQuantity || decimal.Round(r.OpeningQuantity, 3) != r.OpeningQuantity)
        {
            errors["openingQuantity"] = [text("Validation.Stock.Quantity")];
        }

        if (!IsRate(r.OpeningRate)) errors["openingRate"] = [text("Validation.Invoice.Rate")];
        else if (!errors.ContainsKey("openingQuantity") && StockMath.OpeningValue(r.OpeningQuantity, r.OpeningRate) > InvoiceMath.MaxTotal) errors["openingRate"] = [text("Validation.Invoice.TooLarge")];
        if (r.OpeningAsOf > today) errors["openingAsOf"] = [text("Validation.Stock.Date")];
        return errors;
    }

    private static bool IsRate(decimal value) => value is >= 0 and <= InvoiceMath.MaxTotal && decimal.Round(value, 2) == value;

    public static void Apply(Product product, SaveProductRequest r)
    {
        product.Name = r.Name.Trim();
        product.Unit = MasterValidation.Clean(r.Unit);
        product.SaleRate = r.SaleRate;
        product.PurchaseRate = r.PurchaseRate;
        product.Taxable = r.Taxable;
        product.IsActive = r.IsActive;
        if (r.TrackStock is not { } track) return; // from an app that doesn't know them: keep what is saved

        product.TrackStock = track;
        product.OpeningQuantity = r.OpeningQuantity;
        product.OpeningRate = r.OpeningRate;
        product.OpeningAsOf = r.OpeningAsOf;
    }

    public static ProductDto Dto(Product p) => new(
        p.Id, p.Name, p.Unit, p.SaleRate, p.PurchaseRate, p.Taxable, p.IsActive, p.TrackStock, p.OpeningQuantity, p.OpeningRate, p.OpeningAsOf);
}

public static class TaxSettings
{
    /// <summary>Registering needs a PAN, because it is printed on every tax invoice.</summary>
    public static Dictionary<string, string[]> Validate(UpdateTaxRequest r, ValidationText? text = null)
    {
        text ??= MasterValidation.English;
        var errors = new Dictionary<string, string[]>();
        if (r.VatRate is <= 0 or > 100 || decimal.Round(r.VatRate, 2) != r.VatRate) errors["vatRate"] = [text("Validation.Tax.Rate")];
        var pan = MasterValidation.Clean(r.Pan);
        if (pan is not null && (pan.Length > MasterValidation.PanMax || !pan.All(char.IsAsciiDigit)))
        {
            errors["pan"] = [text("Validation.Pan", MasterValidation.PanMax)];
        }
        else if (pan is null && r.VatRegistered)
        {
            errors["pan"] = [text("Validation.Tax.PanNeeded")];
        }

        return errors;
    }

    public static void Apply(Company company, UpdateTaxRequest r)
    {
        company.VatRegistered = r.VatRegistered;
        company.VatRate = r.VatRate;
        company.Pan = MasterValidation.Clean(r.Pan);
    }
}
