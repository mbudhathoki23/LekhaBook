namespace RudhraLekha.Domain;

/// <summary>The document a movement comes from, as a stock report names it.</summary>
public sealed record StockDocument(string? Number, string PartyName);

/// <summary>Everything a stock report is worked out from: the tracked products and what moved them.</summary>
/// <param name="OtherUnits">Products with a line saved in another unit, which was counted as entered.</param>
public sealed record StockBooks(
    IReadOnlyList<Product> Products, ILookup<Guid, StockMovement> Movements,
    IReadOnlyDictionary<Guid, StockDocument> Documents, IReadOnlySet<Guid> OtherUnits)
{
    public StockHistory History(Product product, DateOnly? to) =>
        StockMath.Calculate(StockOpening.Of(product), Movements[product.Id], to);
}
