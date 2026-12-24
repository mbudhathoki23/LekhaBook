using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.UI.Pages.Invoices;

/// <summary>One line while it is being typed.</summary>
public sealed class InvoiceLineDraft
{
    public Guid Key { get; } = Guid.NewGuid();
    public Guid? ProductId { get; set; }
    public string? Description { get; set; }
    public decimal? Quantity { get; set; } = 1;
    public string? Unit { get; set; }
    public decimal? Rate { get; set; }
    public bool PercentDiscount { get; set; } = true;
    public decimal? Discount { get; set; }
    public bool Taxable { get; set; }
    public decimal TaxRate { get; set; }

    /// <summary>A line nothing was typed in is not saved.</summary>
    public bool IsBlank => string.IsNullOrWhiteSpace(Description) && Rate is null;

    public static InvoiceLineDraft From(InvoiceLineDto line) => new()
    {
        ProductId = line.ProductId,
        Description = line.Description,
        Quantity = line.Quantity,
        Unit = line.Unit,
        Rate = line.Rate,
        PercentDiscount = line.DiscountValue == 0 || line.DiscountType == nameof(DiscountType.Percent),
        Discount = line.DiscountValue == 0 ? null : line.DiscountValue,
        Taxable = line.Taxable,
        TaxRate = line.TaxRate,
    };

    public InvoiceLineRequest ToRequest() => new(
        Description?.Trim() ?? string.Empty, Quantity ?? 0, Rate ?? 0, Unit,
        TypeOf(PercentDiscount), Discount ?? 0, Taxable, Taxable ? TaxRate : 0, ProductId);

    /// <summary>The line's amount after its own discount, or null while it can't be worked out.</summary>
    public decimal? Net
    {
        get
        {
            var r = ToRequest();
            var line = InvoiceMath.Calculate(
                [new(r.Quantity, r.Rate, new(PercentDiscount ? DiscountType.Percent : DiscountType.Amount, r.DiscountValue), false, 0)], Domain.Discount.None);
            return line.Lines.Count == 1 ? line.Lines[0].Net : null;
        }
    }

    internal static string TypeOf(bool percent) => percent ? nameof(DiscountType.Percent) : nameof(DiscountType.Amount);
}
