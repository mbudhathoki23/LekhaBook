using RudhraLekha.Domain;

namespace RudhraLekha.Domain.Tests;

public class InvoiceMathTests
{
    private static Discount Percent(decimal value) => new(DiscountType.Percent, value);
    private static Discount Rupees(decimal value) => new(DiscountType.Amount, value);

    private static InvoiceLineInput Line(decimal quantity, decimal rate, Discount? discount = null, bool taxable = true, decimal? taxRate = null) =>
        new(quantity, rate, discount ?? Discount.None, taxable, taxRate ?? (taxable ? 13 : 0));

    [Fact]
    public void Product_and_bill_discounts_come_off_before_vat()
    {
        var result = InvoiceMath.Calculate(
            [Line(10, 100, Percent(10)), Line(2, 250, Rupees(50), taxable: false)], Percent(5));

        Assert.True(result.Ok);
        Assert.Equal(new InvoiceTotals(1350m, 67.50m, 855m, 427.50m, 111.15m, 1393.65m), result.Totals);
        Assert.Equal([45m, 22.50m], result.Lines.Select(l => l.BillDiscount));
        Assert.Equal([100m, 50m], result.Lines.Select(l => l.Discount));
    }

    [Fact]
    public void The_last_line_takes_the_rounding_remainder()
    {
        var result = InvoiceMath.Calculate([Line(1, 33.33m), Line(1, 33.33m), Line(1, 33.33m)], Rupees(10));

        Assert.Equal([3.33m, 3.33m, 3.34m], result.Lines.Select(l => l.BillDiscount));
        Assert.Equal(new InvoiceTotals(99.99m, 10m, 89.99m, 0m, 11.70m, 101.69m), result.Totals);
    }

    [Theory]
    [InlineData(100, "0.01", "0.50")]
    [InlineData(150, "0.01", "0.75")]
    [InlineData(7, "0.03", "0.20")]
    [InlineData(3, "0.05", "0.14")]
    public void Many_tiny_lines_never_get_a_negative_or_oversized_share(int count, string rate, string discount)
    {
        var lines = Enumerable.Repeat(Line(1, decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture)), count).ToList();
        var off = decimal.Parse(discount, System.Globalization.CultureInfo.InvariantCulture);

        var result = InvoiceMath.Calculate(lines, Rupees(off));

        Assert.True(result.Ok);
        Assert.Equal(off, result.Lines.Sum(l => l.BillDiscount));
        Assert.All(result.Lines, l => Assert.InRange(l.BillDiscount, 0m, l.Net));
    }

    [Fact]
    public void Shares_and_totals_always_add_up()
    {
        var random = new Random(20261225);
        for (var run = 0; run < 2000; run++)
        {
            var lines = Enumerable.Range(0, random.Next(1, 12)).Select(_ => Line(
                random.Next(1, 20000) / 1000m, random.Next(0, 100000) / 100m, Percent(random.Next(0, 10001) / 100m),
                random.Next(3) > 0)).ToList();

            var result = InvoiceMath.Calculate(lines, Percent(random.Next(0, 10001) / 100m));

            if (!result.Ok) continue; // nothing left to pay
            var t = result.Totals;
            Assert.Equal(t.Discount, result.Lines.Sum(l => l.BillDiscount));
            Assert.All(result.Lines, l => Assert.InRange(l.BillDiscount, 0m, l.Net));
            Assert.Equal(t.Subtotal - t.Discount, t.Taxable + t.Exempt);
            Assert.Equal(t.Total, t.Taxable + t.Exempt + t.Tax);
        }
    }

    [Fact]
    public void Each_rate_is_taxed_once_on_its_own_total()
    {
        var result = InvoiceMath.Calculate([Line(1, 10.10m), Line(1, 10.10m), Line(1, 100, taxRate: 5)], Discount.None);

        // 20.20 at 13% is 2.626, not twice 1.313.
        Assert.Equal(2.63m + 5m, result.Totals.Tax);
    }

    [Fact]
    public void Halves_round_away_from_zero()
    {
        Assert.Equal(0.13m, InvoiceMath.Calculate([Line(0.5m, 0.25m)], Discount.None).Lines[0].Gross);
        Assert.Equal(0.03m, InvoiceMath.Calculate([Line(1, 0.50m, Percent(5))], Discount.None).Lines[0].Discount);
    }

    public static TheoryData<InvoiceProblemKind, decimal, decimal, DiscountType, decimal, bool, decimal> BadLines => new()
    {
        { InvoiceProblemKind.Quantity, 0, 10, DiscountType.Amount, 0, true, 13 },
        { InvoiceProblemKind.Quantity, -1, 10, DiscountType.Amount, 0, true, 13 },
        { InvoiceProblemKind.Quantity, 1.0001m, 10, DiscountType.Amount, 0, true, 13 },
        { InvoiceProblemKind.Rate, 1, -10, DiscountType.Amount, 0, true, 13 },
        { InvoiceProblemKind.Rate, 1, 10.001m, DiscountType.Amount, 0, true, 13 },
        { InvoiceProblemKind.LineDiscount, 1, 10, DiscountType.Amount, -1, true, 13 },
        { InvoiceProblemKind.LineDiscount, 1, 10, DiscountType.Amount, 10.01m, true, 13 },
        { InvoiceProblemKind.LineDiscount, 1, 10, DiscountType.Percent, 100.01m, true, 13 },
        { InvoiceProblemKind.TaxRate, 1, 10, DiscountType.Amount, 0, true, -1 },
        { InvoiceProblemKind.TaxRate, 1, 10, DiscountType.Amount, 0, true, 101 },
        { InvoiceProblemKind.TaxRate, 1, 10, DiscountType.Amount, 0, false, 13 },
        { InvoiceProblemKind.TooLarge, 999_999_999, 999_999_999, DiscountType.Amount, 0, true, 13 },
    };

    [Theory, MemberData(nameof(BadLines))]
    public void A_bad_line_is_named(
        InvoiceProblemKind expected, decimal quantity, decimal rate, DiscountType type, decimal discount, bool taxable, decimal taxRate)
    {
        var result = InvoiceMath.Calculate(
            [Line(1, 1), new(quantity, rate, new(type, discount), taxable, taxRate)], Discount.None);

        Assert.Equal([new InvoiceProblem(expected, 1)], result.Problems);
    }

    [Fact]
    public void The_whole_document_must_make_sense()
    {
        InvoiceProblemKind Problem(IReadOnlyList<InvoiceLineInput> lines, Discount bill) =>
            Assert.Single(InvoiceMath.Calculate(lines, bill).Problems).Kind;

        Assert.Equal(InvoiceProblemKind.NoLines, Problem([], Discount.None));
        Assert.Equal(InvoiceProblemKind.TooManyLines, Problem([.. Enumerable.Repeat(Line(1, 1), 201)], Discount.None));
        Assert.Equal(InvoiceProblemKind.BillDiscount, Problem([Line(1, 10)], Rupees(10.01m)));
        Assert.Equal(InvoiceProblemKind.BillDiscount, Problem([Line(1, 10)], Percent(101)));
        Assert.Equal(InvoiceProblemKind.BillDiscount, Problem([Line(1, 10)], Rupees(-1)));
        Assert.Equal(InvoiceProblemKind.Total, Problem([Line(1, 10)], Percent(100)));
        Assert.Equal(InvoiceProblemKind.Total, Problem([Line(1, 0)], Discount.None));
        Assert.Equal(InvoiceProblemKind.TooLarge, Problem([.. Enumerable.Repeat(Line(1, 900_000_000_000m), 2)], Discount.None));
    }

    [Fact]
    public void The_largest_document_does_not_overflow()
    {
        var result = InvoiceMath.Calculate([Line(1, InvoiceMath.MaxTotal, taxable: false)], Rupees(InvoiceMath.MaxTotal - 0.01m));
        Assert.Equal(0.01m, result.Totals.Total);
    }
}
