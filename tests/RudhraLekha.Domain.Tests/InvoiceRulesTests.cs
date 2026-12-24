using RudhraLekha.Domain;

namespace RudhraLekha.Domain.Tests;

public class InvoiceRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 25);

    private readonly TestBooks _books = new();
    private readonly Dictionary<BookRole, Account> _roles;

    public InvoiceRulesTests() => _roles = Enum.GetValues<BookRole>()
        .ToDictionary(role => role, role => InvoiceRules.NewAccount(_books.CompanyId, role, nameTaken: false));

    private Invoice Document(InvoiceKind kind, decimal net, decimal tax, bool claimable = true) => new()
    {
        CompanyId = _books.CompanyId,
        Kind = kind,
        PartyId = (kind.IsSale() ? _books.Customer : _books.Supplier).Id,
        PartyName = "Party",
        Date = Today,
        TaxableAmount = net,
        TaxAmount = tax,
        Total = net + tax,
        TaxClaimable = claimable,
    };

    private List<Transaction> Post(Invoice invoice) => InvoiceRules.PostingsOf(invoice).Select(p =>
    {
        var party = invoice.Kind.IsSale() ? _books.Customer : _books.Supplier;
        var entry = invoice.Kind.IsSale()
            ? _books.Txn(p.Type, _roles[p.Account], party, p.Amount)
            : _books.Txn(p.Type, party, _roles[p.Account], p.Amount);
        entry.Id = InvoiceRules.EntryId(invoice.Id, p.Type);
        entry.InvoiceId = invoice.Id;
        return entry;
    }).ToList();

    [Fact]
    public void Documents_post_valid_entries_and_the_books_still_balance()
    {
        var sale = Post(Document(InvoiceKind.SalesInvoice, 1000, 130));
        var purchase = Post(Document(InvoiceKind.PurchaseBill, 500, 65));
        var received = _books.Txn(TransactionType.PaymentIn, _books.Customer, _books.Cash, 400);
        List<Transaction> all = [.. sale, .. purchase, received];
        List<Account> accounts = [.. _books.All, .. _roles.Values];

        Assert.All(all, t => Assert.Empty(PostingRules.Validate(
            t, accounts.Single(a => a.Id == t.FromAccountId), accounts.Single(a => a.Id == t.ToAccountId))));
        var balances = Balances.All(accounts, all);
        Assert.Equal(730m, balances[_books.Customer.Id]);
        Assert.Equal(-565m, balances[_books.Supplier.Id]);
        Assert.Equal(-1000m, balances[_roles[BookRole.Sales].Id]);
        Assert.Equal(500m, balances[_roles[BookRole.Purchases].Id]);
        Assert.Equal(-65m, balances[_roles[BookRole.Vat].Id]); // 130 owed less 65 claimable
        Assert.Equal(0m, balances.Values.Sum() + Balances.OpeningEquity(accounts));
    }

    [Fact]
    public void Vat_that_cannot_be_claimed_is_part_of_the_cost()
    {
        var entry = Assert.Single(InvoiceRules.PostingsOf(Document(InvoiceKind.PurchaseBill, 500, 65, claimable: false)));
        Assert.Equal(new InvoiceRules.Posting(TransactionType.Purchase, BookRole.Purchases, 565), entry);
    }

    [Theory]
    [InlineData(InvoiceKind.SalesProforma)]
    [InlineData(InvoiceKind.PurchaseProforma)]
    public void A_proforma_posts_nothing(InvoiceKind kind) => Assert.Empty(InvoiceRules.PostingsOf(Document(kind, 1000, 130)));

    [Fact]
    public void Without_vat_there_is_no_vat_entry() =>
        Assert.Equal(TransactionType.Sale, Assert.Single(InvoiceRules.PostingsOf(Document(InvoiceKind.SalesInvoice, 100, 0))).Type);

    [Fact]
    public void A_document_is_one_statement_line_with_the_same_closing_balance()
    {
        var sale = Post(Document(InvoiceKind.SalesInvoice, 1000, 130));
        var received = _books.Txn(TransactionType.PaymentIn, _books.Customer, _books.Cash, 400);
        // The VAT entry was added by a later edit, after the payment.
        sale[1].CreatedAtUtc = received.CreatedAtUtc.AddHours(1);

        var ledger = Balances.Ledger(_books.Customer, [.. sale, received]);

        Assert.Equal([(1130m, 0m, 1130m), (0m, 400m, 730m)], ledger.Select(l => (l.Debit, l.Credit, l.Balance)));
        Assert.Equal(TransactionType.Sale, ledger[0].Transaction.Type);
        Assert.Equal(Balances.Of(_books.Customer, [.. sale, received]), ledger[^1].Balance);
    }

    [Fact]
    public void Document_entries_and_ordinary_entries_cannot_be_mixed_up()
    {
        var loose = _books.Txn(TransactionType.Sale, _roles[BookRole.Sales], _books.Customer, 10);
        Assert.NotEmpty(PostingRules.Validate(loose, _roles[BookRole.Sales], _books.Customer));

        var tied = _books.Txn(TransactionType.PaymentIn, _books.Customer, _books.Cash, 10);
        tied.InvoiceId = Guid.CreateVersion7();
        Assert.NotEmpty(PostingRules.Validate(tied, _books.Customer, _books.Cash));
    }

    [Fact]
    public void The_vat_account_is_never_taken_for_the_adjustment_account()
    {
        var vat = _roles[BookRole.Vat];
        Assert.Equal(AccountType.Tax, vat.Type);
        Assert.False(PostingRules.Fits(PostingRules.AccountRole.Adjustment, vat));
        Assert.False(PostingRules.Fits(PostingRules.AccountRole.Tax, _books.Adjustment));
    }

    [Fact]
    public void Two_devices_create_the_same_accounts_and_entries()
    {
        var (company, invoice) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        Assert.Equal(InvoiceRules.AccountId(company, BookRole.Vat), InvoiceRules.AccountId(company, BookRole.Vat));
        Assert.NotEqual(InvoiceRules.AccountId(company, BookRole.Vat), InvoiceRules.AccountId(company, BookRole.Sales));
        Assert.NotEqual(InvoiceRules.AccountId(company, BookRole.Vat), InvoiceRules.AccountId(invoice, BookRole.Vat));
        Assert.NotEqual(InvoiceRules.EntryId(invoice, TransactionType.Sale), InvoiceRules.EntryId(invoice, TransactionType.SaleTax));
        Assert.Equal(8, InvoiceRules.AccountId(company, BookRole.Vat).Version);
    }

    [Theory]
    [InlineData("2026-07-16", CalendarMode.BS, 4, 2082)] // 32 Ashad 2083, or the first of Shrawan: see below
    [InlineData("2026-12-25", CalendarMode.BS, 4, 2083)]
    [InlineData("2026-12-25", CalendarMode.AD, 4, 2026)]
    [InlineData("2026-03-31", CalendarMode.AD, 4, 2025)]
    [InlineData("2026-01-01", CalendarMode.AD, 1, 2026)]
    public void The_fiscal_year_follows_the_company_calendar(string date, CalendarMode calendar, int start, int expected) =>
        Assert.Equal(expected, FiscalYears.Of(DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), calendar, start));

    [Fact]
    public void Numbers_show_the_kind_and_fiscal_year()
    {
        Assert.Equal("INV-2083/84-0001", InvoiceRules.FormatNumber(InvoiceKind.SalesInvoice, 2083, 4, 1));
        Assert.Equal("PB-2099/00-0123", InvoiceRules.FormatNumber(InvoiceKind.PurchaseBill, 2099, 4, 123));
        Assert.Equal("PI-2026-12345", InvoiceRules.FormatNumber(InvoiceKind.SalesProforma, 2026, 1, 12345));
        Assert.StartsWith("PP-", InvoiceRules.FormatNumber(InvoiceKind.PurchaseProforma, 2083, 4, 1));
    }

    private static CompanyMember Member(CompanyRole role, List<string>? custom = null) =>
        new() { UserId = Guid.CreateVersion7(), DisplayName = "x", Role = role, CustomPermissions = custom };

    [Fact]
    public void Sales_and_purchases_have_separate_rights()
    {
        var seller = Member(CompanyRole.EntryPerson, [Permission.SalesCreate, Permission.SalesView]);
        Assert.Null(InvoiceRules.CheckCreate(seller, InvoiceKind.SalesInvoice, Today, Today));
        Assert.Null(InvoiceRules.CheckCreate(seller, InvoiceKind.SalesProforma, Today, Today));
        Assert.NotNull(InvoiceRules.CheckCreate(seller, InvoiceKind.PurchaseBill, Today, Today));
    }

    [Fact]
    public void Entry_person_limits_apply_to_documents()
    {
        var clerk = Member(CompanyRole.EntryPerson);
        var own = Document(InvoiceKind.SalesInvoice, 1, 0);
        own.CreatedBy = clerk.UserId;
        own.CreatedAtUtc = Today.ToDateTime(new TimeOnly(6, 0), DateTimeKind.Utc);
        const string zone = CompanyClock.DefaultTimeZoneId;

        Assert.NotNull(InvoiceRules.CheckCreate(clerk, InvoiceKind.SalesInvoice, Today.AddDays(-1), Today));
        Assert.Null(InvoiceRules.CheckChange(clerk, own, EntryAction.Edit, Today, Today, zone));
        Assert.NotNull(InvoiceRules.CheckChange(clerk, own, EntryAction.Edit, Today.AddDays(-1), Today, zone));
        Assert.NotNull(InvoiceRules.CheckChange(clerk, own, EntryAction.Edit, Today, Today.AddDays(1), zone));
        own.CreatedBy = Guid.CreateVersion7();
        Assert.NotNull(InvoiceRules.CheckChange(clerk, own, EntryAction.Edit, Today, Today, zone));
    }

    [Fact]
    public void Role_templates_cover_documents_and_products()
    {
        var manager = RoleTemplates.For(CompanyRole.Manager);
        Assert.Contains(Permission.SalesEdit, manager);
        Assert.DoesNotContain(Permission.SalesDelete, manager);
        Assert.Contains(Permission.PurchasesDelete, RoleTemplates.For(CompanyRole.Accountant));
        var entry = RoleTemplates.For(CompanyRole.EntryPerson);
        Assert.Contains(Permission.ProductsView, entry);
        Assert.DoesNotContain(Permission.ProductsCreate, entry);
        Assert.DoesNotContain(Permission.PurchasesCreate, RoleTemplates.For(CompanyRole.Owner).Where(Permission.AllowedWhenReadOnly));
    }
}
