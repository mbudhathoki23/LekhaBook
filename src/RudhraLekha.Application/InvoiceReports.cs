using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>One document in a register. A void one keeps its number in the list and counts for nothing.</summary>
public sealed record RegisterRow(InvoiceSummaryDto Document, decimal Taxable, decimal Exempt, decimal Tax, decimal Total)
{
    public bool IsVoid => Document.Status == nameof(TransactionStatus.Void);
}

/// <summary>
/// VAT charged and paid over a period. <paramref name="UnclaimableTax"/> is VAT on purchases made while the business
/// wasn't registered: it is part of their cost and never set against <paramref name="OutputTax"/>.
/// </summary>
public sealed record VatSummary(
    decimal TaxableSales, decimal ExemptSales, decimal OutputTax,
    decimal TaxablePurchases, decimal ExemptPurchases, decimal InputTax, decimal UnclaimableTax)
{
    /// <summary>Above zero is VAT to pay, below zero is VAT to carry forward.</summary>
    public decimal Net => OutputTax - InputTax;
}

/// <summary>Registers of sales and purchases, from the documents themselves. Proformas are in neither.</summary>
public static class InvoiceReports
{
    /// <summary>The documents of <paramref name="kind"/> in the period, in the order they were numbered.</summary>
    public static List<RegisterRow> Register(IEnumerable<InvoiceSummaryDto> documents, InvoiceKind kind, ReportRange range) =>
        documents.Where(d => d.Kind == kind.ToString() && range.Contains(d.Date))
            .OrderBy(d => d.Date).ThenBy(d => d.Number is null).ThenBy(d => d.Number, StringComparer.Ordinal).ThenBy(d => d.CreatedAtUtc)
            .Select(d => d.Status == nameof(TransactionStatus.Void)
                ? new RegisterRow(d, 0, 0, 0, 0)
                : new RegisterRow(d, d.Totals.Taxable, d.Totals.Exempt, d.Totals.Tax, d.Totals.Total))
            .ToList();

    public static VatSummary Vat(IReadOnlyCollection<InvoiceSummaryDto> documents, ReportRange range)
    {
        var sales = Register(documents, InvoiceKind.SalesInvoice, range);
        var purchases = Register(documents, InvoiceKind.PurchaseBill, range);
        return new(
            sales.Sum(r => r.Taxable), sales.Sum(r => r.Exempt), sales.Sum(r => r.Tax),
            purchases.Sum(r => r.Taxable), purchases.Sum(r => r.Exempt),
            purchases.Where(r => r.Document.TaxClaimable).Sum(r => r.Tax),
            purchases.Where(r => !r.Document.TaxClaimable).Sum(r => r.Tax));
    }
}
