using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.UI.Formatting;

/// <summary>Words (as resource keys) and addresses for sales and purchase documents.</summary>
public static class InvoiceLabels
{
    public static string Kind(string kind) => $"Invoices.Kind.{kind}";

    /// <summary>The list a document is in: "sales", "purchases", or its proforma tab.</summary>
    public static string ListHref(InvoiceKind kind) => (kind.IsSale() ? "sales" : "purchases") + (kind.IsProforma() ? "?tab=proforma" : "");

    public static string NewHref(InvoiceKind kind) => $"invoices/new?kind={kind}";

    public static string Href(Guid id) => $"invoices/{id}";

    /// <summary>The heading on paper. A sale is a tax invoice only when it has VAT on it.</summary>
    public static string PrintTitle(InvoiceSummaryDto document) => InvoiceChanges.ParseKind(document.Kind) switch
    {
        InvoiceKind.SalesInvoice => document.Totals.Tax > 0 ? "Invoices.Print.TaxInvoice" : "Invoices.Print.Invoice",
        InvoiceKind.PurchaseBill => "Invoices.Print.PurchaseBill",
        _ => "Invoices.Print.Proforma",
    };

    /// <summary>What needs saying about a document, most important first. Null for an ordinary numbered one.</summary>
    public static string? Status(InvoiceSummaryDto document) =>
        document.Status == nameof(TransactionStatus.Void) ? "Invoices.Status.Void"
        : document.Number is null ? "Invoices.Status.Provisional"
        : document.ConvertedToId is not null ? "Invoices.Status.Converted"
        : null;

    /// <summary>"12.5", without trailing zeros.</summary>
    public static string Quantity(decimal value) => value.ToString("#,##0.###", System.Globalization.CultureInfo.InvariantCulture);
}
