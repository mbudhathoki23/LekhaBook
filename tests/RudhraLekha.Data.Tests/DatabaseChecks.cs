using Microsoft.EntityFrameworkCore;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Tests;

/// <summary>Checks shared by the SQLite and PostgreSQL tests, run against a freshly migrated database.</summary>
internal static class DatabaseChecks
{
    public static async Task RunAllAsync(Func<RudhraLekhaDbContext> newContext)
    {
        SampleBooks.Result books;
        await using (var db = newContext())
        {
            books = await SampleBooks.SeedAsync(db);
        }

        await using (var db = newContext())
        {
            await SqlBalancesMatchDomainAsync(db, books);
        }

        await using (var db = newContext())
        {
            await LedgersMatchDomainAsync(db, books);
        }

        await using (var db = newContext())
        {
            await ValuesRoundTripAsync(db, books);
        }

        await using (var db = newContext())
        {
            await QueriesRespectCompanyAndVisibilityAsync(db, books);
        }
    }

    private static async Task QueriesRespectCompanyAndVisibilityAsync(RudhraLekhaDbContext db, SampleBooks.Result books)
    {
        var companyId = books.Company.Id;
        var other = await SampleBooks.SeedAsync(db);
        var customer = books.Named("Ram Traders");
        var bank = books.Named("NIC Asia");
        var fuel = books.Named("Fuel");
        var commission = books.Named("Commission");
        Assert.Equal(customer.Id, Assert.Single(await db.GetPartiesAsync(companyId, [PartyType.Customer])).Id);
        Assert.Empty(await db.GetPartiesAsync(companyId, []));
        Assert.Equal(bank.Id, (await db.AdjustmentAccountAsync(companyId, bank.Id))!.Id);
        Assert.Null(await db.AdjustmentAccountAsync(other.Company.Id, bank.Id));
        Assert.Null(await db.AdjustmentAccountAsync(companyId, fuel.Id));
        Assert.Equal(books.Named(CompanySeeder.AdjustmentAccountName).Id, await db.AdjustmentSystemIdAsync(companyId));

        var payment = books.Transactions.Single(t => t.Type == TransactionType.PaymentIn && t.Status == TransactionStatus.Posted);
        var candidate = new Transaction
        {
            Type = payment.Type,
            CompanyId = companyId,
            Date = payment.Date,
            Amount = payment.Amount,
            FromAccountId = customer.Id,
            ToAccountId = payment.ToAccountId,
            VoucherNo = "candidate",
        };
        Assert.Null(await db.PostingErrorsAsync(candidate));
        var matches = await db.FindDuplicatesAsync(candidate, customer.Id, [TransactionType.PaymentIn]);
        Assert.Equal(payment.Id, Assert.Single(matches).Id);
        Assert.Empty(await db.FindDuplicatesAsync(candidate, customer.Id, [TransactionType.PaymentOut]));
        Assert.Empty(await db.FindDuplicatesAsync(payment, customer.Id, [TransactionType.PaymentIn]));
        candidate.FromAccountId = other.Named("Ram Traders").Id;
        Assert.Contains("fromAccountId", (await db.PostingErrorsAsync(candidate))!.Keys);

        // Disabled categories reserve the name but cannot be chosen. Deleted rows do neither.
        await db.Accounts.Where(a => a.Id == fuel.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.IsActive, false));
        await db.Accounts.Where(a => a.Id == commission.Id || a.Id == bank.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.IsDeleted, true));

        var active = await db.ActiveCategoriesAsync(companyId);
        Assert.NotEmpty(active);
        Assert.All(active, a => Assert.Equal(companyId, a.CompanyId));
        Assert.DoesNotContain(active, a => a.Id == fuel.Id || a.Id == commission.Id);
        Assert.True(await db.CategoryNameInUseAsync(companyId, AccountType.Expense, "fUEL"));
        Assert.False(await db.CategoryNameInUseAsync(companyId, AccountType.Income, "Commission"));
        Assert.True(await db.CategoryNameInUseAsync(other.Company.Id, AccountType.Income, "Commission"));
        Assert.False(await db.MoneyAccounts(companyId).AnyAsync(a => a.Id == bank.Id));
        Assert.True(await db.MoneyAccounts(companyId, includeDeleted: true).AnyAsync(a => a.Id == bank.Id));
    }

    /// <summary>Statements and single-account balances (used by the party and account screens) agree with the domain.</summary>
    private static async Task LedgersMatchDomainAsync(RudhraLekhaDbContext db, SampleBooks.Result books)
    {
        foreach (var account in books.Accounts.Where(a => a.Type is AccountType.Party or AccountType.Cash or AccountType.Bank))
        {
            var ledger = await db.GetLedgerAsync(books.Company.Id, account.Id);
            var expected = Balances.Ledger(account, books.Transactions);

            Assert.NotNull(ledger);
            Assert.Equal(expected.Select(l => (l.Transaction.Id, l.Balance)), ledger.Lines.Select(l => (l.Transaction.Id, l.Balance)));
            Assert.Equal(Balances.Of(account, books.Transactions), ledger.ClosingBalance);
            Assert.Equal(ledger.ClosingBalance, await db.GetBalanceAsync(account));
            Assert.All(ledger.Lines, l => Assert.NotNull(ledger.OtherSide(l.Transaction)));
        }

        // Another company's id finds nothing.
        Assert.Null(await db.GetLedgerAsync(Guid.CreateVersion7(), books.Named("Cash").Id));
        Assert.True(await db.IsUsedByTransactionsAsync(books.Company.Id, books.Named("Cash").Id));
    }

    private static async Task SqlBalancesMatchDomainAsync(RudhraLekhaDbContext db, SampleBooks.Result books)
    {
        var fromDatabase = await db.GetBalancesAsync(books.Company.Id);
        var fromDomain = Balances.All(books.Accounts, books.Transactions);

        Assert.Equal(fromDomain.Count, fromDatabase.Count);
        foreach (var (accountId, expected) in fromDomain)
        {
            Assert.Equal(expected, fromDatabase[accountId]);
        }

        // Spot values from the hand-calculated week (+ two small fuel bills, voided entry ignored).
        Assert.Equal(6699.70m, fromDatabase[books.Named("Cash").Id]);
        Assert.Equal(450.30m, fromDatabase[books.Named("Fuel").Id]);
        Assert.Equal(5300m, fromDatabase[books.Named("Ram Traders").Id]);
        Assert.Equal(-4500m, fromDatabase[books.Named("Sita Suppliers").Id]);
        Assert.Equal(0m, fromDatabase.Values.Sum() + Balances.OpeningEquity(books.Accounts));
    }

    private static async Task ValuesRoundTripAsync(RudhraLekhaDbContext db, SampleBooks.Result books)
    {
        var customer = await db.Accounts.SingleAsync(a => a.Name == "Ram Traders");
        Assert.Equal(AccountType.Party, customer.Type);
        Assert.Equal(PartyType.Customer, customer.PartyType);
        Assert.Equal(new DateOnly(2026, 11, 1), customer.OpeningAsOf);
        Assert.Equal(DateTimeKind.Utc, customer.CreatedAtUtc.Kind);
        Assert.Equal(SampleBooks.Now, customer.CreatedAtUtc);

        var supplier = await db.Accounts.SingleAsync(a => a.Name == "Sita Suppliers");
        Assert.Equal(BalanceSide.Credit, supplier.OpeningSide);

        // Decimal comparison and ordering run in the database on both providers.
        var bigOnes = await db.Transactions
            .Where(t => t.CompanyId == books.Company.Id && t.Amount >= 3500m)
            .OrderByDescending(t => t.Amount)
            .Select(t => t.Amount)
            .ToListAsync();
        Assert.Equal([7000m, 6000m, 3500m], bigOnes);

        var voided = await db.Transactions.SingleAsync(t => t.Status == TransactionStatus.Void);
        Assert.Equal(999m, voided.Amount);

        // Seeded system accounts are flagged and found by type.
        Assert.True(await db.Accounts.AnyAsync(a => a.Type == AccountType.System && a.IsSystem));
    }
}
