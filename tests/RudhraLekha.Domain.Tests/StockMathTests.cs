using RudhraLekha.Domain;

namespace RudhraLekha.Domain.Tests;

public class StockMathTests
{
    private static readonly Guid Product = Guid.CreateVersion7();
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly StockOpening Nothing = new(0, 0, null);

    private static DateOnly Day(int day) => Start.AddDays(day - 1);

    private static StockMovement Buy(int day, decimal quantity, decimal cost, int? sequence = null) => Move(true, day, quantity, cost, sequence);

    private static StockMovement Sell(int day, decimal quantity, int? sequence = null) => Move(false, day, quantity, 0, sequence);

    private static StockMovement Move(bool purchase, int day, decimal quantity, decimal cost, int? sequence) =>
        new(Product, purchase, Day(day), quantity, cost, Guid.CreateVersion7(), sequence, DateTime.UnixEpoch, 1);

    private static decimal[] SaleCosts(StockHistory history) =>
        history.Entries.Where(e => e.Kind == StockEntryKind.Sale).Select(e => e.Value).ToArray();

    [Fact]
    public void Opening_plus_purchases_less_sales_is_the_balance_at_first_in_first_out_cost()
    {
        var history = StockMath.Calculate(new(10, 1000, null), [Buy(5, 20, 2200), Sell(10, 15)]);

        Assert.Equal(new StockPeriod(10, 1000m, 20, 2200m, 15, 1550m), StockMath.Period(history, Day(1)));
        Assert.Equal((15m, 1650m), (history.Quantity, history.Value));
        Assert.Equal(new StockLayer(Day(5), history.Layers[0].Movement, 15, 1650m), Assert.Single(history.Layers));
    }

    [Fact]
    public void The_last_unit_takes_what_is_left_so_no_paisa_is_lost()
    {
        var history = StockMath.Calculate(Nothing, [Buy(1, 3, 100), Sell(2, 1), Sell(3, 1), Sell(4, 1)]);

        Assert.Equal([33.33m, 33.34m, 33.33m], SaleCosts(history));
        Assert.Equal((0m, 0m), (history.Quantity, history.Value));
        Assert.Empty(history.Layers);
    }

    [Fact]
    public void Goods_sold_before_they_are_bought_get_their_cost_from_the_next_purchase()
    {
        StockMovement[] movements = [Sell(1, 5), Buy(2, 8, 400)];

        var before = StockMath.Calculate(Nothing, movements, to: Day(1));
        Assert.Equal((-5m, 0m, 5m), (before.Quantity, before.Value, before.Uncosted));
        Assert.Equal(5m, Assert.Single(before.Entries).Uncosted);

        var after = StockMath.Calculate(Nothing, movements);
        Assert.Equal(new StockPeriod(-5, 0m, 8, 400m, 0, 250m), StockMath.Period(after, Day(2)));
        Assert.Equal((3m, 150m, 0m), (after.Quantity, after.Value, after.Uncosted));
        Assert.Equal([StockEntryKind.Sale, StockEntryKind.Purchase, StockEntryKind.EarlierSale], after.Entries.Select(e => e.Kind));
    }

    [Fact]
    public void A_purchase_smaller_than_the_shortage_leaves_the_rest_without_a_cost()
    {
        var history = StockMath.Calculate(Nothing, [Sell(1, 5), Buy(2, 2, 90)]);

        Assert.Equal((-3m, 0m, 3m), (history.Quantity, history.Value, history.Uncosted));
        Assert.Empty(history.Layers);
    }

    [Theory]
    [InlineData(true, "855.00", "342.00", "513.00")]
    [InlineData(false, "966.15", "386.46", "579.69")]
    public void A_purchase_costs_its_discounted_net_and_the_vat_that_cant_be_claimed(bool claimable, string layer, string sold, string left)
    {
        var bill = InvoiceMath.Calculate([new(10, 100, new(DiscountType.Percent, 10), true, 13)], new(DiscountType.Percent, 5));
        var cost = Assert.Single(StockMath.PurchaseCosts([(true, 13m, bill.Lines[0].AfterDiscounts)], claimable));
        var history = StockMath.Calculate(Nothing, [Buy(1, 10, cost), Sell(2, 4)]);

        Assert.Equal(Money(layer), cost);
        Assert.Equal([Money(sold)], SaleCosts(history));
        Assert.Equal((6m, Money(left)), (history.Quantity, history.Value));
    }

    [Fact]
    public void The_line_costs_of_a_bill_add_up_to_its_purchase_entry()
    {
        var random = new Random(20261229);
        for (var run = 0; run < 2000; run++)
        {
            var lines = Enumerable.Range(0, random.Next(1, 12)).Select(_ =>
            {
                var taxable = random.Next(3) > 0;
                return new InvoiceLineInput(random.Next(1, 20000) / 1000m, random.Next(0, 100000) / 100m,
                    new(DiscountType.Percent, random.Next(0, 10001) / 100m), taxable, !taxable ? 0 : random.Next(2) == 0 ? 13 : 5);
            }).ToList();
            var bill = InvoiceMath.Calculate(lines, new(DiscountType.Percent, random.Next(0, 10000) / 100m));
            if (!bill.Ok) continue;

            var parts = lines.Select((l, i) => (l.Taxable, l.TaxRate, bill.Lines[i].AfterDiscounts)).ToList();
            var claimed = StockMath.PurchaseCosts(parts, taxClaimable: true);
            var borne = StockMath.PurchaseCosts(parts, taxClaimable: false);

            Assert.Equal(bill.Totals.Taxable + bill.Totals.Exempt, claimed.Sum());
            Assert.Equal(bill.Totals.Total, borne.Sum());
            Assert.All(borne.Zip(claimed), c => Assert.True(c.First >= c.Second));
        }
    }

    [Fact]
    public void On_one_date_purchases_come_first_and_documents_follow_their_number()
    {
        var second = Buy(1, 1, 20, sequence: 2);
        var first = Buy(1, 1, 10, sequence: 1);
        var provisional = Buy(1, 1, 30);

        var history = StockMath.Calculate(Nothing, [Sell(1, 1), provisional, second, first]);

        Assert.Equal([10m], SaleCosts(history));
        Assert.Equal([20m, 30m], history.Layers.Select(l => l.Value));
    }

    [Fact]
    public void Documents_before_the_opening_date_are_ignored_and_those_on_it_count()
    {
        StockMovement[] movements = [Buy(1, 100, 5000), Sell(2, 30), Buy(10, 2, 30), Sell(10, 5)];

        var history = StockMath.Calculate(new(10, 100, Day(10)), movements);

        Assert.Equal(2, history.IgnoredDocuments);
        Assert.Equal(new StockPeriod(10, 100m, 2, 30m, 5, 50m), StockMath.Period(history, Day(1)));
        Assert.Equal((7m, 80m), (history.Quantity, history.Value));
    }

    [Fact]
    public void Stock_that_starts_after_the_report_ends_is_not_there_yet()
    {
        var history = StockMath.Calculate(new(10, 100, Day(10)), [Buy(1, 5, 50)], to: Day(9));

        Assert.Equal((0m, 0m), (history.Quantity, history.Value));
        Assert.Empty(history.Entries);
    }

    [Fact]
    public void Free_goods_are_stock_without_value()
    {
        var history = StockMath.Calculate(Nothing, [Buy(1, 5, 0), Buy(2, 5, 50), Sell(3, 6)]);

        Assert.Equal([10m], SaleCosts(history));
        Assert.Equal((4m, 40m, 0m), (history.Quantity, history.Value, history.Uncosted));
    }

    [Fact]
    public void Every_period_adds_up_and_starts_where_the_last_one_ended()
    {
        var random = new Random(67);
        for (var run = 0; run < 300; run++)
        {
            var movements = Enumerable.Range(0, random.Next(1, 80)).Select(_ => random.Next(2) == 0
                ? Buy(random.Next(1, 61), random.Next(1, 50000) / 1000m, random.Next(0, 1000000) / 100m)
                : Sell(random.Next(1, 61), random.Next(1, 60000) / 1000m)).ToList();
            var opening = new StockOpening(random.Next(0, 20000) / 1000m, random.Next(0, 100000) / 100m,
                random.Next(2) == 0 ? null : Day(random.Next(1, 30)));

            var previous = default(StockPeriod);
            for (var day = 30; day <= 60; day += 10)
            {
                var history = StockMath.Calculate(opening, movements, to: Day(day));
                var period = StockMath.Period(history, Day(day - 9));

                Assert.Equal((history.Quantity, history.Value), (period.ClosingQuantity, period.ClosingValue));
                if (history.Entries.Count > 0) Assert.Equal((history.Entries[^1].BalanceQuantity, history.Entries[^1].BalanceValue), (history.Quantity, history.Value));
                if (day > 30) Assert.Equal((previous.ClosingQuantity, previous.ClosingValue), (period.OpeningQuantity, period.OpeningValue));
                Assert.All(history.Layers, l => Assert.True(l.Quantity > 0 && l.Value >= 0));
                Assert.All(history.Entries, e => Assert.True(e.Value >= 0 && e.BalanceValue >= 0));
                Assert.True(history.Uncosted == 0 || history.Layers.Count == 0);
                previous = period;
            }
        }
    }

    private static decimal Money(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
