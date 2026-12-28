namespace RudhraLekha.Domain;

/// <summary>What a product had when its stock began: a quantity worth <paramref name="Value"/> at the start of <paramref name="AsOf"/>.</summary>
/// <param name="AsOf">Movements before this day are ignored. Null means before the first document.</param>
public sealed record StockOpening(decimal Quantity, decimal Value, DateOnly? AsOf)
{
    public static StockOpening Of(Product product) =>
        new(product.OpeningQuantity, StockMath.OpeningValue(product.OpeningQuantity, product.OpeningRate), product.OpeningAsOf);
}

/// <summary>One line of a purchase bill or sales invoice, as it moves the stock of one product.</summary>
/// <param name="Cost">What a purchase line cost. Not used for a sale, whose cost comes from the stock it takes.</param>
/// <param name="Sequence">The document's number in its fiscal year, or null while it is provisional.</param>
public sealed record StockMovement(
    Guid ProductId, bool IsPurchase, DateOnly Date, decimal Quantity, decimal Cost,
    Guid DocumentId, int? Sequence, DateTime CreatedAtUtc, int LineNo);

public enum StockEntryKind
{
    Opening,
    Purchase,
    Sale,

    /// <summary>The part of a purchase that pays for goods sold before they were in stock.</summary>
    EarlierSale,
}

/// <summary>One step in a product's stock, with the balance after it.</summary>
/// <param name="Movement">The document line behind it, or null for the opening stock.</param>
/// <param name="Value">What came in was worth this, or what went out cost this. Never negative.</param>
/// <param name="Uncosted">How much of a sale had no stock to take its cost from at the time.</param>
public sealed record StockEntry(
    StockEntryKind Kind, DateOnly? Date, StockMovement? Movement, decimal Quantity, decimal Value, decimal Uncosted,
    decimal BalanceQuantity, decimal BalanceValue)
{
    public bool IsIn => Kind is StockEntryKind.Opening or StockEntryKind.Purchase;
}

/// <summary>Stock that is left from one purchase, or from the opening when <paramref name="Movement"/> is null.</summary>
public sealed record StockLayer(DateOnly? Date, StockMovement? Movement, decimal Quantity, decimal Value);

/// <param name="Uncosted">Sold but never bought so far: the balance is below zero by this much.</param>
/// <param name="IgnoredDocuments">Documents left out because they are dated before the opening stock.</param>
public sealed record StockHistory(
    IReadOnlyList<StockEntry> Entries, IReadOnlyList<StockLayer> Layers, decimal Uncosted, int IgnoredDocuments)
{
    public decimal Quantity => Layers.Sum(l => l.Quantity) - Uncosted;

    public decimal Value => Layers.Sum(l => l.Value);
}

/// <summary>Opening + purchases − cost of sales = closing, for quantities and for values.</summary>
public readonly record struct StockPeriod(
    decimal OpeningQuantity, decimal OpeningValue, decimal PurchaseQuantity, decimal PurchaseValue,
    decimal SaleQuantity, decimal SaleCost)
{
    public decimal ClosingQuantity => OpeningQuantity + PurchaseQuantity - SaleQuantity;

    public decimal ClosingValue => OpeningValue + PurchaseValue - SaleCost;
}

/// <summary>
/// The one place stock and its first in, first out value are worked out (D68, D69), on the device and on the server.
/// Money is rounded to 2 decimals, away from zero.
/// </summary>
public static class StockMath
{
    public static decimal OpeningValue(decimal quantity, decimal rate) => InvoiceMath.Round(quantity * rate);

    /// <summary>For showing only. Costs are always taken from a layer's total value.</summary>
    public static decimal UnitCost(decimal value, decimal quantity) => quantity == 0 ? 0 : InvoiceMath.Round(value / quantity);

    /// <summary>
    /// What each line of a purchase bill cost: its net after both discounts, and its share of the VAT when that can't be
    /// claimed. Together they are the bill's Purchase entry.
    /// </summary>
    public static decimal[] PurchaseCosts(
        IReadOnlyList<(bool Taxable, decimal TaxRate, decimal AfterDiscounts)> lines, bool taxClaimable)
    {
        var costs = lines.Select(l => l.AfterDiscounts).ToArray();
        if (taxClaimable) return costs;

        foreach (var (rate, tax) in InvoiceMath.TaxByRate(lines))
        {
            var shares = InvoiceMath.Share(tax, lines.Select(l => l.Taxable && l.TaxRate == rate ? l.AfterDiscounts : 0).ToArray());
            for (var i = 0; i < costs.Length; i++) costs[i] += shares[i];
        }

        return costs;
    }

    /// <summary>The stock of one product up to and including <paramref name="to"/>. Later movements have no influence.</summary>
    public static StockHistory Calculate(StockOpening opening, IEnumerable<StockMovement> movements, DateOnly? to = null)
    {
        var upToDate = movements.Where(m => to is null || m.Date <= to).ToLookup(m => m.Date < opening.AsOf);
        var ledger = new Ledger();
        if (opening.Quantity > 0 && !(opening.AsOf > to)) ledger.Open(opening);

        // By number rather than by time: a backup keeps the number, and the server and its devices agree on it.
        foreach (var movement in upToDate[false].OrderBy(m => m.Date).ThenByDescending(m => m.IsPurchase)
            .ThenBy(m => m.Sequence is null).ThenBy(m => m.Sequence)
            .ThenBy(m => m.CreatedAtUtc).ThenBy(m => m.DocumentId).ThenBy(m => m.LineNo))
        {
            if (movement.IsPurchase) ledger.Buy(movement);
            else ledger.Sell(movement);
        }

        var ignored = upToDate[true].Select(m => m.DocumentId).Distinct().Count();
        return new(ledger.Entries, [.. ledger.Layers], ledger.Shortage, ignored);
    }

    /// <summary>Sums the entries from <paramref name="from"/> on. An opening stock that starts later still counts as opening.</summary>
    public static StockPeriod Period(StockHistory history, DateOnly? from) =>
        history.Entries.Aggregate(default(StockPeriod), (sum, e) => e switch
        {
            _ when IsBefore(e, from) => sum with
            {
                OpeningQuantity = sum.OpeningQuantity + (e.IsIn ? e.Quantity : -e.Quantity),
                OpeningValue = sum.OpeningValue + (e.IsIn ? e.Value : -e.Value),
            },
            { IsIn: true } => sum with { PurchaseQuantity = sum.PurchaseQuantity + e.Quantity, PurchaseValue = sum.PurchaseValue + e.Value },
            _ => sum with { SaleQuantity = sum.SaleQuantity + e.Quantity, SaleCost = sum.SaleCost + e.Value },
        });

    /// <summary>Whether an entry belongs to the opening figures of a period starting on <paramref name="from"/>.</summary>
    public static bool IsBefore(StockEntry entry, DateOnly? from) => entry.Kind == StockEntryKind.Opening || entry.Date < from;

    /// <summary>The running state of one calculation.</summary>
    private sealed class Ledger
    {
        private decimal _quantity;
        private decimal _value;

        public List<StockEntry> Entries { get; } = [];

        public LinkedList<StockLayer> Layers { get; } = new();

        /// <summary>Quantity sold that no purchase has covered yet. Above zero only while there are no layers.</summary>
        public decimal Shortage { get; private set; }

        public void Open(StockOpening opening)
        {
            Layers.AddLast(new StockLayer(opening.AsOf, null, opening.Quantity, opening.Value));
            Add(StockEntryKind.Opening, opening.AsOf, null, opening.Quantity, opening.Value);
        }

        public void Buy(StockMovement purchase)
        {
            var layer = new StockLayer(purchase.Date, purchase, purchase.Quantity, purchase.Cost);
            Add(StockEntryKind.Purchase, purchase.Date, purchase, purchase.Quantity, purchase.Cost);

            var owed = Math.Min(Shortage, layer.Quantity);
            if (owed > 0)
            {
                (var cost, layer) = Take(layer, owed);
                Shortage -= owed;
                Add(StockEntryKind.EarlierSale, purchase.Date, purchase, 0, cost);
            }

            if (layer.Quantity > 0) Layers.AddLast(layer);
        }

        public void Sell(StockMovement sale)
        {
            var (left, cost) = (sale.Quantity, 0m);
            while (left > 0 && Layers.First is { } oldest)
            {
                var taken = Math.Min(left, oldest.Value.Quantity);
                (var part, oldest.Value) = Take(oldest.Value, taken);
                cost += part;
                left -= taken;
                if (oldest.Value.Quantity == 0) Layers.RemoveFirst();
            }

            Shortage += left;
            Add(StockEntryKind.Sale, sale.Date, sale, sale.Quantity, cost, left);
        }

        /// <summary>The cost of a part of a layer. All of it takes the whole value, so nothing is lost to rounding.</summary>
        private static (decimal Cost, StockLayer Left) Take(StockLayer layer, decimal quantity)
        {
            var cost = quantity == layer.Quantity ? layer.Value : InvoiceMath.Round(layer.Value * quantity / layer.Quantity);
            return (cost, layer with { Quantity = layer.Quantity - quantity, Value = layer.Value - cost });
        }

        private void Add(StockEntryKind kind, DateOnly? date, StockMovement? movement, decimal quantity, decimal value, decimal uncosted = 0)
        {
            var sign = kind is StockEntryKind.Opening or StockEntryKind.Purchase ? 1 : -1;
            _quantity += sign * quantity;
            _value += sign * value;
            Entries.Add(new(kind, date, movement, quantity, value, uncosted, _quantity, _value));
        }
    }
}
