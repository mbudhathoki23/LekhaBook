using RudhraLekha.Contracts;
using RudhraLekha.UI.Formatting;

namespace RudhraLekha.UI.Pages.Transactions;

/// <summary>The entries that sales and purchase documents post, as the list of entries shows them.</summary>
public static class DocumentEntries
{
    private static bool IsTax(TransactionDto entry) => entry.Type is "SaleTax" or "PurchaseTax";

    /// <summary>One row for each document: its VAT is added to the sale or purchase it belongs to.</summary>
    public static List<TransactionDto> Fold(IReadOnlyList<TransactionDto> entries)
    {
        var tax = entries.Where(e => e.InvoiceId is not null && IsTax(e)).ToLookup(e => (e.InvoiceId!.Value, e.Status));
        return [.. entries.Where(e => e.InvoiceId is null || !IsTax(e)).Select(e =>
            e.InvoiceId is { } document ? e with { Amount = e.Amount + tax[(document, e.Status)].Sum(t => t.Amount) } : e)];
    }

    /// <summary>A document's row opens the document: its entries are only changed through it.</summary>
    public static string Href(TransactionDto entry) =>
        entry.InvoiceId is { } document ? InvoiceLabels.Href(document) : $"transactions/{entry.Id}/edit";
}
