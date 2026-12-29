using RudhraLekha.Application.Import;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application.Tests;

public class ImportTests
{
    private static readonly Guid Cash = Guid.NewGuid();
    private static readonly Guid Bank = Guid.NewGuid();
    private static readonly Guid Ram = Guid.NewGuid();
    private static readonly Guid Fuel = Guid.NewGuid();
    private static readonly Guid General = Guid.NewGuid();
    private static readonly Guid Commission = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 11, 26);

    private static ImportBooks Books(params TransactionDto[] entries) => new(
        [new PartyDto(Ram, "Ram Traders", "Customer", null, null, null, null, null, null, 0, "ToReceive", null, 0, DateTime.UtcNow)],
        [
            new MoneyAccountDto(Cash, "Cash", "Cash", null, null, 0, null, true, 0),
            new MoneyAccountDto(Bank, "Nabil Bank", "Bank", null, null, 0, null, false, 0),
        ],
        [new CategoryDto(Fuel, "Fuel", "Expense"), new CategoryDto(General, "General", "Expense"), new CategoryDto(Commission, "Commission", "Income")],
        entries,
        Today);

    private static TransactionDto Existing(TransactionType type, DateOnly date, decimal amount, Guid from, Guid to) => new(
        Guid.NewGuid(), Guid.NewGuid(), type.ToString(), "1", date, amount, from, to, null, null, null, "Posted", Guid.NewGuid(), DateTime.UtcNow);

    /// <summary>Plans a table whose columns are found from its first row, as the screen does.</summary>
    private static ImportPlan Plan(
        ImportKind kind, string[][] rows, ImportBooks? books = null, Func<ImportOptions, ImportOptions>? change = null)
    {
        var header = ImportColumns.DetectHeaderRow(rows, kind);
        var options = new ImportOptions
        {
            Kind = kind,
            HeaderRow = header,
            Columns = ImportColumns.Guess(rows[header], kind),
            DefaultMoneyAccountId = Cash,
            DefaultExpenseId = General,
            DefaultIncomeId = Commission,
        };
        return ImportPlanner.Build(rows, change?.Invoke(options) ?? options, books ?? Books());
    }

    [Theory]
    [InlineData("1,00,000.00", 100000, false, null)]
    [InlineData("1,000,000.50", 1000000.50, false, null)]
    [InlineData("Rs. 500/-", 500, false, null)]
    [InlineData("रू १,२५०", 1250, false, null)]
    [InlineData("(250.75)", 250.75, true, null)]
    [InlineData("-40", 40, true, null)]
    [InlineData("1200 Dr", 1200, false, 'D')]
    [InlineData("1,200.00Cr.", 1200, false, 'C')]
    public void Reads_amounts_as_other_apps_write_them(string text, double value, bool negative, char? drCr)
    {
        Assert.True(ImportValues.TryAmount(text, out var amount));
        Assert.Equal(new ImportAmount((decimal)value, negative, drCr), amount);
    }

    [Theory]
    [InlineData("12,5")] // a decimal comma must not become 125
    [InlineData("1.234,56")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("12 items")]
    public void Refuses_text_that_isnt_an_amount(string text) => Assert.False(ImportValues.TryAmount(text, out _));

    [Theory]
    [InlineData("2026-11-26", "2026-11-26")]
    [InlineData("26/11/2026", "2026-11-26")]
    [InlineData("26 Nov 2026", "2026-11-26")]
    [InlineData("26-Nov-26", "2026-11-26")]
    [InlineData("November 26, 2026", "2026-11-26")]
    [InlineData("2026-11-26T10:15:00", "2026-11-26")]
    [InlineData("2083/08/10", "2026-11-26")] // Bikram Sambat, by its year
    [InlineData("२०८३-०८-१०", "2026-11-26")]
    [InlineData("10 Mangsir 2083", "2026-11-26")]
    public void Reads_ad_and_bs_dates(string text, string expected)
    {
        Assert.True(ImportValues.TryDate(text, ImportCalendar.Auto, ImportDateOrder.DayFirst, out var date));
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), date);
    }

    [Theory]
    [InlineData("2095/01/01")] // beyond the calendar table: refused, never shifted
    [InlineData("31/02/2026")]
    [InlineData("soon")]
    public void Refuses_dates_it_cannot_place(string text) =>
        Assert.False(ImportValues.TryDate(text, ImportCalendar.Auto, ImportDateOrder.DayFirst, out _));

    [Fact]
    public void Works_out_month_first_dates_from_the_whole_column()
    {
        Assert.Equal(ImportDateOrder.MonthFirst, ImportValues.DetectOrder(["01/02/2026", "11/26/2026"]));
        Assert.Equal(ImportDateOrder.DayFirst, ImportValues.DetectOrder(["01/02/2026"]));
    }

    [Fact]
    public void Finds_the_heading_row_under_a_title()
    {
        string[][] rows = [["My Shop", "Party list"], ["S.N.", "Party Name", "Mobile No.", "To Receive", "To Give"], ["1", "A", "98", "5", ""]];

        Assert.Equal(1, ImportColumns.DetectHeaderRow(rows, ImportKind.Parties));
        Assert.Equal(
            [ImportField.Skip, ImportField.Name, ImportField.Phone, ImportField.ToReceive, ImportField.ToGive],
            ImportColumns.Guess(rows[1], ImportKind.Parties));
    }

    [Fact]
    public void Parties_get_their_opening_balance_and_side_and_known_names_are_not_added_again()
    {
        var plan = Plan(ImportKind.Parties,
        [
            ["Name", "Phone", "Balance", "Party Type"],
            ["Sita Store", "9800000000.0", "-1,500.00", "Supplier"],
            ["Hari", "", "250 Dr", ""],
            ["Gita", "", "400 To Give", ""],
            ["ram  traders", "", "10", ""],
            ["Hari", "", "", ""],
            ["Total", "", "260", ""],
            ["Bad", "", "many", ""],
        ]);

        var sita = plan.Rows[0].Party!;
        Assert.Equal(("Supplier", 1500m, "ToGive", "9800000000"), (sita.PartyType, sita.OpeningBalance, sita.OpeningSide, sita.Phone));
        Assert.Equal(("Customer", 250m, "ToReceive"), (plan.Rows[1].Party!.PartyType, plan.Rows[1].Party!.OpeningBalance, plan.Rows[1].Party!.OpeningSide));
        Assert.Equal((400m, "ToGive"), (plan.Rows[2].Party!.OpeningBalance, plan.Rows[2].Party!.OpeningSide));
        Assert.Equal(
            [ImportRowStatus.Ready, ImportRowStatus.Ready, ImportRowStatus.Ready, ImportRowStatus.Duplicate,
             ImportRowStatus.Duplicate, ImportRowStatus.Skipped, ImportRowStatus.Error],
            plan.Rows.Select(r => r.Status));
        Assert.Equal(3, plan.Rows.Count(r => r.Selected));
    }

    [Fact]
    public void Entries_are_posted_between_the_right_accounts()
    {
        var plan = Plan(ImportKind.Entries,
        [
            ["Date", "Type", "Party Name", "Amount", "Payment Method", "Category", "Remarks"],
            ["2083/08/01", "Payment In #7", "Ram Traders", "1,000", "Cash", "", "advance"],
            ["2083/08/02", "Payment Out", "New Supplier", "500", "Nabil Bank", "", ""],
            ["2083/08/03", "Expense", "", "300", "", "Fuel", ""],
            ["2083/08/03", "Expense", "", "90", "", "Tea", "office"],
            ["2083/08/04", "Income", "", "75", "", "Commission", ""],
            ["2083/08/05", "Sales", "Ram Traders", "900", "", "", ""],
            ["2083/08/06", "Barter", "Ram Traders", "900", "", "", ""],
            ["2083/08/07", "Payment In", "Ram Traders", "12.345", "Cash", "", ""],
            ["2083/09/29", "Payment In", "Ram Traders", "5", "Cash", "", ""],
            ["2083/08/08", "Payment In", "Ram Traders", "5", "Khalti", "", ""],
            ["", "", "Total", "2,000", "", "", ""],
        ]);

        var rows = plan.Rows;
        Assert.Equal((Ram, Cash), (rows[0].Entry!.FromAccountId, rows[0].Entry!.ToAccountId));
        var supplier = Assert.Single(plan.NewParties);
        Assert.Equal(("New Supplier", (Guid?)supplier.Id), (supplier.Name, rows[1].NewPartyId));
        Assert.Equal((Bank, supplier.Id!.Value), (rows[1].Entry!.FromAccountId, rows[1].Entry!.ToAccountId));
        Assert.Equal((Cash, Fuel), (rows[2].Entry!.FromAccountId, rows[2].Entry!.ToAccountId));
        // A category the books don't have falls back to the default, and its name is kept.
        Assert.Equal((General, "Tea · office"), (rows[3].Entry!.ToAccountId, rows[3].Entry!.Remarks));
        Assert.Equal((Commission, Cash), (rows[4].Entry!.FromAccountId, rows[4].Entry!.ToAccountId));
        Assert.Equal(("Import.Row.Unsupported", ImportRowStatus.Skipped), (rows[5].Note!.Key, rows[5].Status));
        Assert.Equal("Import.Row.UnknownType", rows[6].Note!.Key);
        Assert.Equal("Import.Row.BadAmount", rows[7].Note!.Key);
        Assert.Equal("Import.Row.FutureDate", rows[8].Note!.Key);
        Assert.Equal("Import.Row.NoAccountNamed", rows[9].Note!.Key);
        Assert.Equal(ImportRowStatus.Skipped, rows[10].Status);
        Assert.Equal(["Sales", "Barter"], plan.UnknownTypes);
    }

    [Fact]
    public void The_user_can_say_what_an_unknown_type_means_or_leave_it_out()
    {
        var plan = Plan(ImportKind.Entries,
            [["Date", "Type", "Party", "Amount"], ["2026-11-01", "Barter", "Ram Traders", "9"], ["2026-11-01", "Gift", "Ram Traders", "9"]],
            change: o => o with { TypeChoices = new Dictionary<string, TransactionType?> { ["Barter"] = TransactionType.PaymentIn, ["Gift"] = null } });

        Assert.Equal(nameof(TransactionType.PaymentIn), plan.Rows[0].Entry!.Type);
        Assert.Equal(ImportRowStatus.Skipped, plan.Rows[1].Status);
    }

    [Fact]
    public void Entries_already_in_the_books_are_matched_one_for_one()
    {
        var date = new DateOnly(2026, 11, 1);
        var plan = Plan(ImportKind.Entries,
            [["Date", "Type", "Party", "Amount"], ["2026-11-01", "Payment In", "Ram Traders", "100"], ["2026-11-01", "Payment In", "Ram Traders", "100"]],
            Books(Existing(TransactionType.PaymentIn, date, 100, Ram, Cash)));

        Assert.Equal([ImportRowStatus.Duplicate, ImportRowStatus.Ready], plan.Rows.Select(r => r.Status));
        Assert.Equal([false, true], plan.Rows.Select(r => r.Selected));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_payment_cannot_also_hide_an_unrelated_deposit_on_the_same_statement(bool exactFirst)
    {
        string[] payment = ["2026-11-03", "Payment In", "Ram Traders", "40"];
        string[] income = ["2026-11-03", "Income", "", "40"];
        var books = Books(Existing(TransactionType.PaymentIn, new(2026, 11, 3), 40, Ram, Bank));
        var plan = Plan(ImportKind.Statement,
            [["Date", "Type", "Party", "Deposit"], exactFirst ? payment : income, exactFirst ? income : payment],
            books, o => o with { StatementAccountId = Bank });

        Assert.Equal(2, plan.Rows.Count);
        Assert.Equal(ImportRowStatus.Duplicate, plan.Rows.Single(r => r.Type == TransactionType.PaymentIn).Status);
        var deposit = plan.Rows.Single(r => r.Type == TransactionType.OtherIncome);
        Assert.Equal(ImportRowStatus.Ready, deposit.Status);
        Assert.True(deposit.Selected);
    }

    [Fact]
    public void A_party_statement_turns_debit_into_money_given_and_credit_into_money_got()
    {
        var plan = Plan(ImportKind.Statement,
        [
            ["Ram Traders", "Statement"],
            ["Date", "Particulars", "Details", "Debit", "Credit", "Balance"],
            ["2083/08/01", "Opening balance", "", "", "", "100"],
            ["2083/08/02", "Payment Out #3", "Cash", "50", "", "150"],
            ["2083/08/03", "Payment In", "Cash", "", "20", "130"],
        ], change: o => o with { StatementAccountId = Ram });

        Assert.Equal(ImportRowStatus.Skipped, plan.Rows[0].Status);
        Assert.Equal((nameof(TransactionType.PaymentOut), Cash, Ram), (plan.Rows[1].Entry!.Type, plan.Rows[1].Entry!.FromAccountId, plan.Rows[1].Entry!.ToAccountId));
        Assert.Equal((nameof(TransactionType.PaymentIn), Ram, Cash), (plan.Rows[2].Entry!.Type, plan.Rows[2].Entry!.FromAccountId, plan.Rows[2].Entry!.ToAccountId));
    }

    [Theory]
    [InlineData("सुरु बाँकी")] // what the Nepali screens and statements say
    [InlineData("सुरु मौज्दात")]
    public void A_nepali_opening_row_is_left_out(string words)
    {
        var plan = Plan(ImportKind.Statement,
        [
            ["Date", "Particulars", "Details", "Debit", "Credit", "Balance"],
            ["2083/08/01", words, "", "", "", "100"],
            ["2083/08/02", "Payment Out #3", "Cash", "50", "", "150"],
        ], change: o => o with { StatementAccountId = Ram });

        Assert.Equal((ImportRowStatus.Skipped, "Import.Row.Opening"), (plan.Rows[0].Status, plan.Rows[0].Note!.Key));
    }

    /// <summary>The layout of the statement CSV this app's report links download (D24).</summary>
    [Fact]
    public void This_apps_own_party_statement_csv_reads_back()
    {
        var plan = Plan(ImportKind.Statement,
        [
            ["Test Kirana", "Ram Traders"],
            ["Date", "Particulars", "Details", "Cheque no.", "Gave / Added", "Got / Reduced", "Balance"],
            ["", "Opening balance", "", "", "", "", "100.00"],
            ["2083/08/02", "Payment Out #3", "Cash · advance", "", "50.00", "", "150.00"],
            ["2083/08/03", "Payment In", "Cash", "00123", "", "20.00", "130.00"],
            ["2083/08/04", "Balance added", "", "", "5.00", "", "135.00"],
        ], change: o => o with
        {
            StatementAccountId = Ram,
            TypeNames = new Dictionary<string, TransactionType> { [ImportValues.Normalize("Balance added")] = TransactionType.PartyAdjustAdd },
        });

        Assert.Equal(
            [ImportRowStatus.Skipped, ImportRowStatus.Ready, ImportRowStatus.Ready, ImportRowStatus.Skipped],
            plan.Rows.Select(r => r.Status));
        Assert.Equal((50m, "Cash · advance"), (plan.Rows[1].Entry!.Amount, plan.Rows[1].Entry!.Remarks));
        Assert.Equal((20m, "00123"), (plan.Rows[2].Entry!.Amount, plan.Rows[2].Entry!.ChequeNo));
    }

    [Fact]
    public void A_bank_statement_posts_withdrawals_and_deposits_against_the_chosen_account()
    {
        var date = new DateOnly(2026, 11, 3);
        var plan = Plan(ImportKind.Statement,
        [
            ["Txn Date", "Description", "Withdrawal", "Deposit", "Balance"],
            ["01/11/2026", "ATM", "500.00", "", "9,500.00"],
            ["02/11/2026", "Interest", "-", "25.00", "9,525.00"],
            ["03/11/2026", "Already typed in", "40", "", "9,485.00"],
            ["", "continued description", "", "", ""],
        ], Books(Existing(TransactionType.Expense, date, 40, Bank, Fuel)), o => o with { StatementAccountId = Bank });

        Assert.Equal((nameof(TransactionType.Expense), Bank, General, "ATM"),
            (plan.Rows[0].Entry!.Type, plan.Rows[0].Entry!.FromAccountId, plan.Rows[0].Entry!.ToAccountId, plan.Rows[0].Entry!.Remarks));
        Assert.Equal((nameof(TransactionType.OtherIncome), Commission, Bank),
            (plan.Rows[1].Entry!.Type, plan.Rows[1].Entry!.FromAccountId, plan.Rows[1].Entry!.ToAccountId));
        Assert.Equal(ImportRowStatus.Duplicate, plan.Rows[2].Status); // entered by hand under another category
        Assert.Equal(ImportRowStatus.Skipped, plan.Rows[3].Status);
        Assert.Empty(plan.NewParties);
    }

    [Theory]
    [InlineData(ImportKind.Entries)]
    [InlineData(ImportKind.Statement)]
    public void A_chosen_default_type_never_reverses_the_direction_the_file_shows(ImportKind kind)
    {
        var plan = Plan(kind,
            [["Date", "Debit", "Credit", "Category"], ["2026-11-01", "10", "", ""], ["2026-11-02", "", "20", ""]],
            change: o => o with { DefaultType = TransactionType.Expense, StatementAccountId = Cash });

        Assert.Equal([nameof(TransactionType.Expense), nameof(TransactionType.OtherIncome)], plan.Rows.Select(r => r.Entry!.Type));
    }

    [Fact]
    public void A_signed_amount_column_gives_the_direction()
    {
        var plan = Plan(ImportKind.Statement,
            [["Date", "Narration", "Amount"], ["2026-11-01", "in", "100"], ["2026-11-02", "out", "-30"]],
            change: o => o with { StatementAccountId = Cash });

        Assert.Equal([nameof(TransactionType.OtherIncome), nameof(TransactionType.Expense)], plan.Rows.Select(r => r.Entry!.Type));
    }

    [Fact]
    public async Task Saving_adds_a_new_party_once_and_a_retry_saves_only_what_is_left()
    {
        var plan = Plan(ImportKind.Entries,
        [
            ["Date", "Type", "Party", "Amount"],
            ["2026-11-01", "Payment In", "Hari", "1"],
            ["2026-11-02", "Payment In", "Hari", "2"],
            ["2026-11-03", "Payment In", "Hari", "3"],
        ]);
        var parties = new List<Guid>();
        var entries = new List<Guid>();
        var offline = true;

        Task<ImportReply> AddEntry(CreateTransactionRequest r)
        {
            if (offline && r.Amount == 2)
            {
                return Task.FromResult(new ImportReply("offline", Stop: true));
            }

            entries.Add(r.Id!.Value);
            return Task.FromResult(new ImportReply());
        }

        Task<ImportReply> AddParty(SavePartyRequest r)
        {
            parties.Add(r.Id!.Value);
            return Task.FromResult(new ImportReply());
        }

        Assert.False(await ImportRunner.RunAsync(plan, AddParty, AddEntry, () => { }));
        offline = false;
        Assert.True(await ImportRunner.RunAsync(plan, AddParty, AddEntry, () => { }));

        Assert.Single(parties);
        Assert.Equal(plan.Rows.Select(r => r.Entry!.Id!.Value), entries);
        Assert.All(plan.Rows, r => Assert.True(r.Saved));
    }

    [Fact]
    public async Task Stopping_after_creating_a_party_defers_its_entry_and_resumes_without_another_party_save()
    {
        var plan = Plan(ImportKind.Entries, [["Date", "Type", "Party", "Amount"], ["2026-11-01", "Payment In", "Hari", "1"]]);
        using var stop = new CancellationTokenSource();
        var parties = 0;
        var entries = 0;

        Task<ImportReply> Party(SavePartyRequest request)
        {
            parties++;
            stop.Cancel();
            return Task.FromResult(new ImportReply());
        }

        Task<ImportReply> Entry(CreateTransactionRequest request)
        {
            entries++;
            return Task.FromResult(new ImportReply());
        }

        Assert.Equal(1, plan.PendingPartyCount());
        Assert.False(await ImportRunner.RunAsync(plan, Party, Entry, () => { }, stop.Token));
        Assert.Equal(0, plan.PendingPartyCount());
        Assert.Equal(0, entries);
        Assert.False(plan.Rows[0].Saved);
        Assert.True(await ImportRunner.RunAsync(plan, Party, Entry, () => { }));
        Assert.Equal(1, parties);
        Assert.Equal(1, entries);
        Assert.True(plan.Rows[0].Saved);
    }

    [Fact]
    public async Task A_full_import_indexes_new_parties_in_one_pass_and_posts_in_file_order()
    {
        var rows = Enumerable.Range(1, ImportLimits.MaxRows - 1)
            .Select(n => new[] { "2026-11-01", "Payment In", $"Customer {n}", "1" })
            .Prepend(["Date", "Type", "Party", "Amount"]).ToArray();
        var plan = Plan(ImportKind.Entries, rows);
        var parties = new CountedParties(plan.NewParties);
        var entries = new List<Guid>();
        Assert.Equal(ImportLimits.MaxRows - 1, parties.Count);
        await ImportRunner.RunAsync(plan with { NewParties = parties },
            _ => Task.FromResult(new ImportReply()),
            r =>
            {
                entries.Add(r.FromAccountId);
                return Task.FromResult(new ImportReply());
            }, () => { });

        Assert.Equal(plan.NewParties.Select(p => p.Id!.Value), entries);
        Assert.Equal(parties.Count, parties.Reads);
    }

    private sealed class CountedParties(IReadOnlyList<SavePartyRequest> parties) : IReadOnlyList<SavePartyRequest>
    {
        public int Reads { get; private set; }
        public int Count => parties.Count;
        public SavePartyRequest this[int index] => parties[index];

        public IEnumerator<SavePartyRequest> GetEnumerator()
        {
            foreach (var party in parties)
            {
                Reads++;
                yield return party;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Only documents post to the built-in Sales and Purchases accounts (D53), so their names can't be matched.</summary>
    private static ImportBooks BooksWithDocuments() => Books() with
    {
        Categories =
        [
            .. Books().Categories,
            new CategoryDto(Guid.NewGuid(), "Purchases", "Expense", BuiltIn: true),
            new CategoryDto(Guid.NewGuid(), "Sales", "Income", BuiltIn: true),
        ],
    };

    [Theory]
    [InlineData("purchases", "Expense", "General")]
    [InlineData("Sales", "OtherIncome", "Commission")]
    public void A_row_naming_a_built_in_category_goes_to_the_default_and_says_so(string category, string type, string head)
    {
        // Without a type or direction in the file, the category's kind still gives the type.
        var row = Plan(ImportKind.Entries, [["Date", "Category", "Amount"], ["2026-11-01", category, "10"]], BooksWithDocuments()).Rows[0];

        Assert.Equal((ImportRowStatus.Ready, type), (row.Status, row.Entry?.Type));
        Assert.Contains(head, row.Title);
        Assert.Equal(category, row.Entry!.Remarks);
        Assert.Equal("Import.Row.BuiltInCategory", row.Note?.Key);
        Assert.Equal([category, head], row.Note!.Args);
    }

    [Fact]
    public void A_built_in_category_on_a_statement_line_is_explained_too()
    {
        var row = Plan(
            ImportKind.Statement, [["Date", "Debit", "Credit", "Category"], ["2026-11-01", "10", "", "Purchases"], ["2026-11-02", "", "20", "Sales"]],
            BooksWithDocuments(), o => o with { StatementAccountId = Bank }).Rows;

        Assert.All(row, r => Assert.Equal("Import.Row.BuiltInCategory", r.Note?.Key));
    }

    [Fact]
    public void A_built_in_category_is_never_the_default()
    {
        var books = BooksWithDocuments();
        var purchases = books.Categories.Single(c => c.Name == "Purchases").Id;
        var row = Plan(
            ImportKind.Entries, [["Date", "Type", "Amount"], ["2026-11-01", "Expense", "10"]], books, o => o with { DefaultExpenseId = purchases }).Rows[0];

        Assert.Equal((ImportRowStatus.Error, "Import.Row.ChooseCategory"), (row.Status, row.Note?.Key));
    }

    [Fact]
    public async Task A_row_whose_new_party_is_refused_reports_why_and_is_not_posted()
    {
        var plan = Plan(ImportKind.Entries, [["Date", "Type", "Party", "Amount"], ["2026-11-01", "Payment In", "Hari", "1"]]);

        await ImportRunner.RunAsync(
            plan,
            _ => Task.FromResult(new ImportReply("not allowed")),
            _ => throw new InvalidOperationException("must not be posted"),
            () => { });

        Assert.Equal(("not allowed", false), (plan.Rows[0].SaveError, plan.Rows[0].Saved));
    }
}
