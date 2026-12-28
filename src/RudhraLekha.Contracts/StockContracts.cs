namespace RudhraLekha.Contracts;

// Stock reports (D68–D71). Everything here is worked out when it is asked for. Values are first in, first out cost.

/// <param name="Uncosted">Sold but not bought so far. The balance is below zero by this much and its cost is not known.</param>
/// <param name="OtherUnits">A saved line has another unit than the product; its quantity was counted as entered.</param>
public sealed record StockSummaryRowDto(
    Guid ProductId, string Name, string? Unit,
    decimal OpeningQuantity, decimal OpeningValue,
    decimal PurchaseQuantity, decimal PurchaseValue,
    decimal SaleQuantity, decimal SaleCost,
    decimal BalanceQuantity, decimal BalanceValue,
    decimal Uncosted, bool OtherUnits)
{
    public bool IsEmpty => (OpeningQuantity, OpeningValue, PurchaseQuantity, PurchaseValue, SaleQuantity, SaleCost, BalanceQuantity)
        is (0, 0, 0, 0, 0, 0, 0);
}

/// <param name="Kind">"Purchase", "Sale", or "EarlierSale": the part of a purchase that pays for goods sold before they were in stock.</param>
/// <param name="Uncosted">How much of a sale had no stock to take its cost from.</param>
public sealed record StockLedgerLineDto(
    string Kind, DateOnly Date, Guid DocumentId, string? Number, string PartyName,
    decimal QuantityIn, decimal QuantityOut, decimal ValueIn, decimal Cost, decimal Uncosted,
    decimal BalanceQuantity, decimal BalanceValue);

/// <param name="IgnoredDocuments">Documents left out because they are dated before <paramref name="OpeningAsOf"/>.</param>
public sealed record StockLedgerDto(
    StockSummaryRowDto Totals, DateOnly? OpeningAsOf, int IgnoredDocuments, IReadOnlyList<StockLedgerLineDto> Lines);

/// <summary>What is left of one purchase. <paramref name="DocumentId"/> is null for the opening stock.</summary>
/// <param name="UnitCost">For reading only: <paramref name="Value"/> is exact, this is rounded.</param>
public sealed record StockLayerDto(
    DateOnly? Date, Guid? DocumentId, string? Number, string? PartyName, decimal Quantity, decimal UnitCost, decimal Value);

public sealed record StockValuationRowDto(
    Guid ProductId, string Name, string? Unit, decimal Quantity, decimal Value, decimal Uncosted, bool OtherUnits,
    IReadOnlyList<StockLayerDto> Layers);

/// <param name="HasTrackedProducts">False when no product has stock turned on, rather than everything being sold out.</param>
public sealed record StockValuationDto(bool HasTrackedProducts, IReadOnlyList<StockValuationRowDto> Products);
