using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>The three stock reports, from the same books on the device and the server (D71).</summary>
public static class StockReports
{
    /// <summary>One row per tracked product, by name, including those with nothing in them.</summary>
    public static List<StockSummaryRowDto> Summary(StockBooks books, ReportRange range) =>
        ByName(books).Select(p => Row(books, p, books.History(p, range.To), range.From)).ToList();

    /// <summary>Every movement of one product in the period, or null when its stock isn't tracked.</summary>
    public static StockLedgerDto? Ledger(StockBooks books, Guid productId, ReportRange range)
    {
        if (books.Products.FirstOrDefault(p => p.Id == productId) is not { } product) return null;
        var history = books.History(product, range.To);
        return new(Row(books, product, history, range.From), product.OpeningAsOf, history.IgnoredDocuments,
            [.. history.Entries.Where(e => !StockMath.IsBefore(e, range.From)).Select(e => Line(books, e))]);
    }

    /// <summary>What the stock is made of. Its total is the closing value of the summary on the same date.</summary>
    public static StockValuationDto Valuation(StockBooks books, DateOnly? asOf) => new(books.Products.Count > 0,
        [.. ByName(books).Select(p => (Product: p, History: books.History(p, asOf))).Where(x => x.History.Quantity != 0)
            .Select(x => new StockValuationRowDto(x.Product.Id, x.Product.Name, x.Product.Unit, x.History.Quantity, x.History.Value,
                x.History.Uncosted, books.OtherUnits.Contains(x.Product.Id), [.. x.History.Layers.Select(l => Layer(books, l))]))]);

    private static IEnumerable<Product> ByName(StockBooks books) =>
        books.Products.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id);

    private static StockSummaryRowDto Row(StockBooks books, Product product, StockHistory history, DateOnly? from)
    {
        var p = StockMath.Period(history, from);
        return new(product.Id, product.Name, product.Unit, p.OpeningQuantity, p.OpeningValue, p.PurchaseQuantity, p.PurchaseValue,
            p.SaleQuantity, p.SaleCost, p.ClosingQuantity, p.ClosingValue, history.Uncosted, books.OtherUnits.Contains(product.Id));
    }

    private static StockLedgerLineDto Line(StockBooks books, StockEntry entry)
    {
        var movement = entry.Movement!; // only the opening has none, and it is never a line
        var document = books.Documents[movement.DocumentId];
        return new(entry.Kind.ToString(), movement.Date, movement.DocumentId, document.Number, document.PartyName,
            entry.IsIn ? entry.Quantity : 0, entry.IsIn ? 0 : entry.Quantity, entry.IsIn ? entry.Value : 0, entry.IsIn ? 0 : entry.Value,
            entry.Uncosted, entry.BalanceQuantity, entry.BalanceValue);
    }

    private static StockLayerDto Layer(StockBooks books, StockLayer layer)
    {
        var document = layer.Movement is { } movement ? books.Documents[movement.DocumentId] : null;
        return new(layer.Date, layer.Movement?.DocumentId, document?.Number, document?.PartyName, layer.Quantity,
            StockMath.UnitCost(layer.Value, layer.Quantity), layer.Value);
    }
}
