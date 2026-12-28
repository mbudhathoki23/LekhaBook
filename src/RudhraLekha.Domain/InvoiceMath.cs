namespace RudhraLekha.Domain;

public readonly record struct Discount(DiscountType Type, decimal Value)
{
    public static Discount None => new(DiscountType.Amount, 0);
}

public sealed record InvoiceLineInput(decimal Quantity, decimal Rate, Discount Discount, bool Taxable, decimal TaxRate);

public sealed record InvoiceLineAmounts(decimal Gross, decimal Discount, decimal Net, decimal BillDiscount)
{
    public decimal AfterDiscounts => Net - BillDiscount;
}

public readonly record struct InvoiceTotals(
    decimal Subtotal, decimal Discount, decimal Taxable, decimal Exempt, decimal Tax, decimal Total);

public enum InvoiceProblemKind
{
    NoLines,
    TooManyLines,
    Quantity,
    Rate,
    LineDiscount,
    TaxRate,
    BillDiscount,
    TooLarge,
    Total,
}

/// <param name="Line">Index of the line it is about, or null for the whole document.</param>
public readonly record struct InvoiceProblem(InvoiceProblemKind Kind, int? Line = null);

public sealed record InvoiceCalculation(
    InvoiceTotals Totals, IReadOnlyList<InvoiceLineAmounts> Lines, IReadOnlyList<InvoiceProblem> Problems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// The one place document amounts are worked out (D51): the form preview, the device and the server all call it.
/// Every step rounds to 2 decimals, away from zero.
/// </summary>
public static class InvoiceMath
{
    public const int MaxLines = 200;

    public const decimal MaxQuantity = 999_999_999.999m;

    /// <summary>Largest line or document amount. Leaves room for the products below without decimal overflow.</summary>
    public const decimal MaxTotal = 999_999_999_999.99m;

    public static InvoiceCalculation Calculate(IReadOnlyList<InvoiceLineInput> lines, Discount billDiscount)
    {
        if (lines.Count is 0 or > MaxLines)
        {
            return Failed([new(lines.Count == 0 ? InvoiceProblemKind.NoLines : InvoiceProblemKind.TooManyLines)]);
        }

        var problems = new List<InvoiceProblem>();
        var amounts = new List<InvoiceLineAmounts>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var (line, problem) = Line(lines[i]);
            if (problem is { } kind) problems.Add(new(kind, i));
            amounts.Add(line);
        }

        if (problems.Count > 0) return Failed(problems);

        var subtotal = amounts.Sum(l => l.Net);
        if (subtotal > MaxTotal) return Failed([new(InvoiceProblemKind.TooLarge)]);
        if (AmountOf(billDiscount, subtotal) is not { } discount) return Failed([new(InvoiceProblemKind.BillDiscount)]);

        var shares = Share(discount, amounts.Select(l => l.Net).ToArray());
        amounts = amounts.Select((l, i) => l with { BillDiscount = shares[i] }).ToList();

        var taxable = amounts.Where((_, i) => lines[i].Taxable).Sum(l => l.AfterDiscounts);
        var exempt = amounts.Where((_, i) => !lines[i].Taxable).Sum(l => l.AfterDiscounts);
        var tax = TaxByRate(lines.Select((l, i) => (l.Taxable, l.TaxRate, amounts[i].AfterDiscounts))).Sum(rate => rate.Tax);
        var total = taxable + exempt + tax;

        var totals = new InvoiceTotals(subtotal, discount, taxable, exempt, tax, total);
        InvoiceProblem[] result = total <= 0 ? [new(InvoiceProblemKind.Total)]
            : total > MaxTotal ? [new(InvoiceProblemKind.TooLarge)] : [];
        return new(totals, amounts, result);
    }

    /// <summary>VAT per rate, highest rate first. Each rate is rounded once, on its whole discounted amount.</summary>
    public static IReadOnlyList<(decimal Rate, decimal Tax)> TaxByRate(IEnumerable<(bool Taxable, decimal Rate, decimal AfterDiscounts)> lines) =>
        lines.Where(l => l.Taxable)
            .GroupBy(l => l.Rate)
            .Select(rate => (rate.Key, Round(rate.Sum(l => l.AfterDiscounts) * rate.Key / 100)))
            .OrderByDescending(rate => rate.Key)
            .ToList();

    private static InvoiceCalculation Failed(IReadOnlyList<InvoiceProblem> problems) => new(default, [], problems);

    private static (InvoiceLineAmounts, InvoiceProblemKind?) Line(InvoiceLineInput line)
    {
        var none = new InvoiceLineAmounts(0, 0, 0, 0);
        if (line.Quantity is <= 0 or > MaxQuantity || decimal.Round(line.Quantity, 3) != line.Quantity) return (none, InvoiceProblemKind.Quantity);
        if (line.Rate is < 0 or > MaxTotal || !HasTwoDecimals(line.Rate)) return (none, InvoiceProblemKind.Rate);
        if (line.TaxRate is < 0 or > 100 || !HasTwoDecimals(line.TaxRate) || (!line.Taxable && line.TaxRate != 0)) return (none, InvoiceProblemKind.TaxRate);

        var gross = Round(line.Quantity * line.Rate);
        if (gross > MaxTotal) return (none, InvoiceProblemKind.TooLarge);
        return AmountOf(line.Discount, gross) is { } discount
            ? (new(gross, discount, gross - discount, 0), null)
            : (none, InvoiceProblemKind.LineDiscount);
    }

    /// <summary>The discount in money, or null when it is negative, over 100% or larger than its base.</summary>
    private static decimal? AmountOf(Discount discount, decimal of)
    {
        if (discount.Value < 0 || discount.Value > MaxTotal || !HasTwoDecimals(discount.Value)) return null;
        if (discount.Type == DiscountType.Percent) return discount.Value > 100 ? null : Round(of * discount.Value / 100);
        return discount.Value > of ? null : discount.Value;
    }

    /// <summary>
    /// Splits an amount over the lines by their net: the bill discount, or VAT that is part of the cost. The amount is
    /// at most the sum of the nets. The last line takes the rounding remainder. With many tiny lines the remainder can be
    /// more than that line can bear (or less than nothing), so every share stays between zero and its line's net, and any
    /// excess moves back to earlier lines.
    /// </summary>
    internal static decimal[] Share(decimal amount, IReadOnlyList<decimal> nets)
    {
        var shares = new decimal[nets.Count];
        if (amount == 0) return shares;

        var total = nets.Sum();
        var last = Enumerable.Range(0, nets.Count).Last(i => nets[i] > 0);
        var left = amount;
        for (var i = 0; i < last; i++)
        {
            shares[i] = Math.Min(left, Math.Min(nets[i], Round(amount * nets[i] / total)));
            left -= shares[i];
        }

        for (var i = last; i >= 0 && left > 0; i--)
        {
            var extra = Math.Min(left, nets[i] - shares[i]);
            shares[i] += extra;
            left -= extra;
        }

        return shares;
    }

    private static bool HasTwoDecimals(decimal value) => decimal.Round(value, 2) == value;

    internal static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
}
