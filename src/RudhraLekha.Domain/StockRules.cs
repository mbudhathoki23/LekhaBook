namespace RudhraLekha.Domain;

public static class StockRules
{
    /// <summary>A stock report needs every one of these: with a part of the documents its balance would be wrong (D71).</summary>
    public static IReadOnlyList<string> ReportPermissions { get; } =
        [Permission.ReportsTransactions, Permission.ProductsView, Permission.SalesView, Permission.PurchasesView];
}
