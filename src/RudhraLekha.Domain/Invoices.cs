namespace RudhraLekha.Domain;

/// <summary>What a sales or purchase document is (D50). A proforma is a quotation: it posts nothing.</summary>
public enum InvoiceKind
{
    SalesInvoice,
    PurchaseBill,
    SalesProforma,
    PurchaseProforma,
}

public enum DiscountType
{
    Percent,
    Amount,
}

/// <summary>What a built-in account is for. It is looked up by this role, never by its name or id (D53).</summary>
public enum BookRole
{
    Sales,
    Purchases,
    Vat,
}

/// <summary>
/// Something the company buys or sells. Its stock is worked out from the opening stock here and the document lines
/// linked to it, never stored (D67, <see cref="StockMath"/>).
/// </summary>
public sealed class Product : SyncEntity
{
    public required string Name { get; set; }

    public string? Unit { get; set; }

    public decimal SaleRate { get; set; }

    public decimal PurchaseRate { get; set; }

    public bool Taxable { get; set; } = true;

    public bool IsActive { get; set; } = true;

    /// <summary>Whether documents move its stock. Off for a service.</summary>
    public bool TrackStock { get; set; }

    public decimal OpeningQuantity { get; set; }

    /// <summary>What one unit of the opening stock cost.</summary>
    public decimal OpeningRate { get; set; }

    /// <summary>The opening is the stock at the start of this day; earlier documents don't count. Null means before the first one.</summary>
    public DateOnly? OpeningAsOf { get; set; }
}

/// <summary>
/// A sales invoice, purchase bill or proforma with its lines. The party's details, the rates and the totals are
/// kept as issued. Balances never read them: they come from the document's <see cref="Transaction"/> rows.
/// </summary>
public sealed class Invoice : SyncEntity
{
    public InvoiceKind Kind { get; set; }

    /// <summary>For example INV-2083/84-0001, or null on a device until the server assigns it.</summary>
    public string? Number { get; set; }

    /// <summary>Fiscal year the number was counted in (its first calendar year).</summary>
    public int? FiscalYear { get; set; }

    public int? Sequence { get; set; }

    public DateOnly Date { get; set; }

    public DateOnly? DueDate { get; set; }

    public Guid PartyId { get; set; }

    public required string PartyName { get; set; }

    public string? PartyAddress { get; set; }

    public string? PartyPan { get; set; }

    /// <summary>The number printed on the supplier's own bill.</summary>
    public string? SupplierBillNo { get; set; }

    public string? Remarks { get; set; }

    public DiscountType DiscountType { get; set; }

    public decimal DiscountValue { get; set; }

    /// <summary>Sum of the lines after their own discounts, before the bill discount.</summary>
    public decimal Subtotal { get; set; }

    public decimal DiscountAmount { get; set; }

    public decimal TaxableAmount { get; set; }

    public decimal ExemptAmount { get; set; }

    public decimal TaxAmount { get; set; }

    public decimal Total { get; set; }

    /// <summary>Whether VAT goes to the VAT account. False when an unregistered buyer bears it as cost.</summary>
    public bool TaxClaimable { get; set; } = true;

    /// <summary>
    /// The VAT on a sale when a VAT registered business last saved it. Once registration has ended the sale's VAT may be
    /// lowered and put back, but never go above this (D52). Null on other documents and on ones saved before it was kept.
    /// </summary>
    public decimal? RegisteredTax { get; set; }

    /// <summary>The most VAT the sale may carry in a business that is no longer registered.</summary>
    public decimal TaxCeiling => Math.Max(RegisteredTax ?? 0, TaxAmount);

    public TransactionStatus Status { get; set; } = TransactionStatus.Posted;

    /// <summary>The proforma this document was made from.</summary>
    public Guid? SourceInvoiceId { get; set; }

    public List<InvoiceLine> Lines { get; set; } = [];

    public bool IsLive => Status == TransactionStatus.Posted && !IsDeleted;

    public InvoiceTotals Totals => new(Subtotal, DiscountAmount, TaxableAmount, ExemptAmount, TaxAmount, Total);
}

/// <summary>One line as issued. Identified by its document and position; it travels inside the document.</summary>
public sealed class InvoiceLine
{
    public Guid InvoiceId { get; set; }

    public int LineNo { get; set; }

    /// <summary>The catalogue entry it was picked from. The amounts are the line's own; the link moves that product's stock.</summary>
    public Guid? ProductId { get; set; }

    public required string Description { get; set; }

    public decimal Quantity { get; set; }

    public string? Unit { get; set; }

    public decimal Rate { get; set; }

    public DiscountType DiscountType { get; set; }

    public decimal DiscountValue { get; set; }

    public bool Taxable { get; set; }

    public decimal TaxRate { get; set; }

    public decimal Gross { get; set; }

    public decimal DiscountAmount { get; set; }

    public decimal Net { get; set; }

    /// <summary>This line's share of the bill discount.</summary>
    public decimal BillDiscount { get; set; }
}
