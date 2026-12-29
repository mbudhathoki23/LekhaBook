namespace RudhraLekha.Contracts;

// Sales invoices, purchase bills, proformas and the product list (D50–D57). Enum values travel as strings:
// Kind "SalesInvoice"/"PurchaseBill"/"SalesProforma"/"PurchaseProforma"; DiscountType "Percent"/"Amount".

public sealed record ProductDto(
    Guid Id, string Name, string? Unit, decimal SaleRate, decimal PurchaseRate, bool Taxable, bool IsActive,
    bool TrackStock = false, decimal OpeningQuantity = 0, decimal OpeningRate = 0, DateOnly? OpeningAsOf = null);

/// <summary>Create or edit a product. On create the client picks <paramref name="Id"/> (UUIDv7), so a retry can't add it twice.</summary>
/// <param name="TrackStock">
/// Null when the sender knows nothing of stock, as an app from before D68 does: the saved stock details then stay as they
/// are. Otherwise all four are saved as sent, and a null <paramref name="OpeningAsOf"/> clears the date.
/// </param>
public sealed record SaveProductRequest(
    string Name, string? Unit = null, decimal SaleRate = 0, decimal PurchaseRate = 0, bool Taxable = true,
    bool IsActive = true, Guid? Id = null,
    bool? TrackStock = null, decimal OpeningQuantity = 0, decimal OpeningRate = 0, DateOnly? OpeningAsOf = null);

public sealed record InvoiceLineRequest(
    string Description, decimal Quantity, decimal Rate, string? Unit = null,
    string DiscountType = "Amount", decimal DiscountValue = 0,
    bool Taxable = false, decimal TaxRate = 0, Guid? ProductId = null);

public sealed record InvoiceTotalsDto(
    decimal Subtotal, decimal Discount, decimal Taxable, decimal Exempt, decimal Tax, decimal Total);

/// <summary>
/// A whole document, for creating and for editing (an edit sends everything; the kind and source can't change).
/// <paramref name="Totals"/> are what the user saw: the server works them out again and refuses a difference.
/// </summary>
public sealed record SaveInvoiceRequest(
    Guid Id,
    string Kind,
    DateOnly Date,
    Guid PartyId,
    IReadOnlyList<InvoiceLineRequest> Lines,
    InvoiceTotalsDto Totals,
    string DiscountType = "Amount",
    decimal DiscountValue = 0,
    DateOnly? DueDate = null,
    string? SupplierBillNo = null,
    string? Remarks = null,
    Guid? SourceInvoiceId = null);

public sealed record InvoiceLineDto(
    Guid? ProductId, string Description, decimal Quantity, string? Unit, decimal Rate,
    string DiscountType, decimal DiscountValue, bool Taxable, decimal TaxRate,
    decimal Gross, decimal DiscountAmount, decimal Net, decimal BillDiscount);

/// <summary>
/// A document without its lines, for lists and registers. <paramref name="Number"/> is null while it is provisional.
/// <paramref name="TaxClaimable"/> is false when the VAT is part of the cost. <paramref name="TaxCeiling"/> is the most VAT
/// a sale may carry once the business is no longer registered.
/// </summary>
public sealed record InvoiceSummaryDto(
    Guid Id,
    string Kind,
    string? Number,
    DateOnly Date,
    DateOnly? DueDate,
    Guid PartyId,
    string PartyName,
    string? PartyPan,
    string? SupplierBillNo,
    InvoiceTotalsDto Totals,
    bool TaxClaimable,
    string Status,
    Guid? ConvertedToId,
    string? ConvertedToNumber,
    Guid CreatedBy,
    DateTime CreatedAtUtc,
    decimal TaxCeiling = 0);

public sealed record InvoiceDto(
    InvoiceSummaryDto Summary,
    string? PartyAddress,
    string? Remarks,
    string DiscountType,
    decimal DiscountValue,
    Guid? SourceInvoiceId,
    IReadOnlyList<InvoiceLineDto> Lines);

/// <summary>The company's VAT settings and the PAN printed with them.</summary>
public sealed record UpdateTaxRequest(bool VatRegistered, decimal VatRate, string? Pan);

public sealed record SyncInvoiceUpdatePayload(Guid Id, SaveInvoiceRequest Invoice);

public sealed record SyncProductUpdatePayload(Guid Id, SaveProductRequest Product);

public sealed record MigrateProductDto(
    Guid Id, string Name, string? Unit, decimal SaleRate, decimal PurchaseRate, bool Taxable, bool IsActive, bool IsDeleted = false,
    bool TrackStock = false, decimal OpeningQuantity = 0, decimal OpeningRate = 0, DateOnly? OpeningAsOf = null);

/// <summary>A document in a backup or an upgrade: what was entered plus what was issued with it.</summary>
public sealed record MigrateInvoiceDto(
    SaveInvoiceRequest Invoice,
    string? Number,
    int? FiscalYear,
    int? Sequence,
    string PartyName,
    string? PartyAddress,
    string? PartyPan,
    bool TaxClaimable,
    string Status,
    bool IsDeleted = false,
    decimal? RegisteredTax = null);
