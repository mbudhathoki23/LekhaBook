using Microsoft.EntityFrameworkCore;
using RudhraLekha.Domain;

namespace RudhraLekha.Data;

/// <summary>Reads stock the same way on the device and the server (D68, D71). Nothing here is stored.</summary>
public static class StockQueries
{
    /// <summary>
    /// The movements up to <paramref name="to"/> of every tracked product, or of <paramref name="productId"/> only.
    /// A deleted product is included while documents still move it.
    /// </summary>
    public static async Task<StockBooks> StockAsync(
        this RudhraLekhaDbContext db, Guid companyId, DateOnly? to, Guid? productId = null, CancellationToken ct = default)
    {
        var products = await db.Products.AsNoTracking()
            .Where(p => p.CompanyId == companyId && p.TrackStock && (productId == null || p.Id == productId))
            .ToListAsync(ct);
        var tracked = products.ToDictionary(p => p.Id);
        if (tracked.Count == 0) return new([], Array.Empty<StockMovement>().ToLookup(m => m.ProductId), new Dictionary<Guid, StockDocument>(), new HashSet<Guid>());

        // A purchase comes with all its lines, because VAT that can't be claimed is shared over them.
        var lines = await (
            from i in db.Invoices.AsNoTracking().IgnoreAutoIncludes()
            where i.CompanyId == companyId && !i.IsDeleted && i.Status == TransactionStatus.Posted && (to == null || i.Date <= to)
                && (i.Kind == InvoiceKind.PurchaseBill || i.Kind == InvoiceKind.SalesInvoice)
                && (productId == null || i.Lines.Any(l => l.ProductId == productId))
            from l in i.Lines
            where l.ProductId != null || (i.Kind == InvoiceKind.PurchaseBill && !i.TaxClaimable)
            select new
            {
                i.Id, i.Kind, i.Number, i.Sequence, i.Date, i.PartyName, i.CreatedAtUtc, i.TaxClaimable,
                l.LineNo, l.ProductId, l.Quantity, l.Unit, l.Taxable, l.TaxRate, AfterDiscounts = l.Net - l.BillDiscount,
            }).ToListAsync(ct);

        var movements = new List<StockMovement>(lines.Count);
        var documents = new Dictionary<Guid, StockDocument>();
        var otherUnits = new HashSet<Guid>();
        foreach (var document in lines.GroupBy(l => l.Id))
        {
            var rows = document.OrderBy(l => l.LineNo).ToList();
            var purchase = rows[0].Kind == InvoiceKind.PurchaseBill;
            var costs = purchase
                ? StockMath.PurchaseCosts([.. rows.Select(l => (l.Taxable, l.TaxRate, l.AfterDiscounts))], rows[0].TaxClaimable)
                : new decimal[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.ProductId is not { } id || !tracked.TryGetValue(id, out var product)) continue;
                movements.Add(new(id, purchase, row.Date, row.Quantity, costs[i], row.Id, row.Sequence, row.CreatedAtUtc, row.LineNo));
                documents[row.Id] = new(row.Number, row.PartyName);
                if (IsOtherUnit(row.Unit, product.Unit)) otherUnits.Add(id);
            }
        }

        var moved = movements.ToLookup(m => m.ProductId);
        return new([.. products.Where(p => !p.IsDeleted || moved.Contains(p.Id))], moved, documents, otherUnits);
    }

    /// <summary>Whether a live purchase bill or sales invoice has a line for this product.</summary>
    public static Task<bool> IsProductOnDocumentsAsync(
        this RudhraLekhaDbContext db, Guid companyId, Guid productId, CancellationToken ct = default) =>
        db.Invoices.AnyAsync(i => i.CompanyId == companyId && !i.IsDeleted && i.Status == TransactionStatus.Posted
            && (i.Kind == InvoiceKind.PurchaseBill || i.Kind == InvoiceKind.SalesInvoice)
            && i.Lines.Any(l => l.ProductId == productId), ct);

    /// <summary>Why this product can't be deleted, or null: its stock would vanish from the reports (D68).</summary>
    public static async Task<string?> CheckDeleteProductAsync(
        this RudhraLekhaDbContext db, Product product, CancellationToken ct = default) =>
        product.OpeningQuantity > 0 || await db.IsProductOnDocumentsAsync(product.CompanyId, product.Id, ct)
            ? "This product has stock or is on a sales invoice or purchase bill, so it can't be deleted. Turn off Active instead."
            : null;

    private static bool IsOtherUnit(string? line, string? product) =>
        !string.IsNullOrWhiteSpace(line) && !string.IsNullOrWhiteSpace(product)
        && !string.Equals(line.Trim(), product.Trim(), StringComparison.OrdinalIgnoreCase);
}
