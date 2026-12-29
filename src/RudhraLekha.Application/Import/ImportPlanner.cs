using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using static RudhraLekha.Domain.TransactionType;

namespace RudhraLekha.Application.Import;

/// <summary>
/// Decides what every row of a table would become. Nothing is guessed silently: a row that can't be read is an
/// error with a reason, and anything that looks already entered is left unselected.
/// </summary>
public static class ImportPlanner
{
    /// <summary>The entry types an import can add; adjustments have no screen yet and are not imported.</summary>
    public static readonly IReadOnlyList<TransactionType> EntryTypes = [PaymentIn, PaymentOut, Expense, OtherIncome, TransferMoney];

    private static readonly Dictionary<string, TransactionType> Words = Normalized(new()
    {
        [PaymentIn] = ["payment in", "receipt", "received", "money received", "payment received", "you got", "got", "भुक्तानी प्राप्त"],
        [PaymentOut] = ["payment out", "payment", "paid", "payment made", "you gave", "gave", "भुक्तानी गरिएको"],
        [Expense] = ["expense", "expenses", "खर्च"],
        [OtherIncome] = ["income", "other income", "आम्दानी"],
        [TransferMoney] = ["transfer", "transfer money", "money transfer", "contra", "रकम ट्रान्सफर"],
    });

    // Kinds other apps have that move no money here, or that this app can't add yet.
    private static readonly HashSet<string> Unsupported = new(new[]
    {
        "sales", "sale", "sales invoice", "purchase", "purchases", "purchase invoice", "sales return", "purchase return",
        "credit note", "debit note", "quotation", "add balance", "reduce balance", "adjustment", "add money", "reduce money",
        "party adjustment",
    }.Select(ImportValues.Normalize));

    private static readonly HashSet<string> TotalWords = new(new[]
    {
        "total", "totals", "grand total", "sub total", "closing balance", "balance c/d", "total balance", "जम्मा", "कुल जम्मा",
    }.Select(ImportValues.Normalize));

    private static readonly HashSet<string> OpeningWords = new(new[]
    {
        "opening balance", "balance b/d", "balance b/f", "brought forward", "opening", "सुरु बाँकी", "सुरु मौज्दात", "शुरु मौज्दात",
    }.Select(ImportValues.Normalize));

    public static ImportPlan Build(IReadOnlyList<IReadOnlyList<string>> rows, ImportOptions options, ImportBooks books)
    {
        var builder = new Builder(rows, options, books);
        for (var i = options.HeaderRow + 1; i < rows.Count; i++)
        {
            builder.Add(i);
        }

        return builder.Plan();
    }

    private static Dictionary<string, TransactionType> Normalized(Dictionary<TransactionType, string[]> words) =>
        words.SelectMany(p => p.Value.Append(p.Key.ToString()).Select(w => (Word: ImportValues.Normalize(w), p.Key)))
            .DistinctBy(p => p.Word)
            .ToDictionary(p => p.Word, p => p.Key);

    /// <summary>One planning run: the lookups, and what earlier rows have already used.</summary>
    private sealed class Builder
    {
        private readonly IReadOnlyList<IReadOnlyList<string>> _rows;
        private readonly ImportOptions _options;
        private readonly DateOnly _today;
        private readonly ImportAccounts _accounts;
        private readonly ImportMatches _matches;
        private readonly ImportSheet _sheet;
        private readonly string? _header;

        private readonly List<ImportRow> _result = [];
        private readonly List<string> _unknownTypes = [];
        private readonly HashSet<string> _seenTypes = new(StringComparer.OrdinalIgnoreCase);

        public Builder(IReadOnlyList<IReadOnlyList<string>> rows, ImportOptions options, ImportBooks books)
        {
            (_rows, _options, _today) = (rows, options, books.Today);
            _accounts = new ImportAccounts(options, books);
            _matches = new ImportMatches(books, options);
            _header = options.HeaderRow >= 0 && options.HeaderRow < rows.Count ? Joined(rows[options.HeaderRow]) : null;
            _sheet = new ImportSheet(rows, options);
        }

        public ImportPlan Plan()
        {
            _matches.MatchRemaining();
            foreach (var row in _result)
            {
                row.Selected = row.Status == ImportRowStatus.Ready;
            }

            return new ImportPlan(_result, _accounts.NewParties, _unknownTypes);
        }

        public void Add(int index)
        {
            var cells = _rows[index];
            if (cells.All(string.IsNullOrWhiteSpace))
            {
                return;
            }

            // A report that spans pages repeats its headings.
            if (_header is not null && Joined(cells) == _header)
            {
                return;
            }

            var row = new ImportRow { Line = index + 1, Detail = Preview(cells) };
            _result.Add(row);
            if (_options.Kind == ImportKind.Parties)
            {
                AddParty(row, cells);
            }
            else
            {
                AddEntry(row, cells);
            }
        }

        // ---------------- Parties ----------------

        private void AddParty(ImportRow row, IReadOnlyList<string> cells)
        {
            var name = _sheet.Cell(cells, ImportField.Name);
            if (name.Length == 0 || TotalWords.Contains(ImportValues.Normalize(name)))
            {
                row.Skip("Import.Row.NotData");
                return;
            }

            row.Title = name;
            if (!TryOpening(row, cells, out var opening, out var side))
            {
                return;
            }

            DateOnly? asOf = null;
            if (_sheet.Cell(cells, ImportField.Date) is { Length: > 0 } dateText)
            {
                if (!_sheet.TryDate(row, dateText, out var date))
                {
                    return;
                }

                asOf = date;
            }

            var type = ImportValues.Normalize(_sheet.Cell(cells, ImportField.PartyType)) switch
            {
                "customer" or "ग्राहक" => Domain.PartyType.Customer,
                "supplier" or "vendor" or "आपूर्तिकर्ता" => Domain.PartyType.Supplier,
                _ => _options.DefaultPartyType,
            };

            var request = new SavePartyRequest(
                name,
                type.ToString(),
                CleanPhone(_sheet.Cell(cells, ImportField.Phone)),
                MasterValidation.Clean(_sheet.Cell(cells, ImportField.Email)),
                MasterValidation.Clean(_sheet.Cell(cells, ImportField.Address)),
                MasterValidation.Clean(_sheet.Cell(cells, ImportField.Pan)),
                OpeningBalance: opening,
                OpeningSide: MasterValidation.OpeningSideName(side),
                OpeningAsOf: asOf,
                Id: Guid.CreateVersion7());

            row.Party = request;
            row.Date = asOf;
            row.Amount = side == BalanceSide.Debit ? opening : -opening;
            row.Detail = string.Join(" · ", new[] { request.Phone, request.Address }.Where(v => v is not null));

            if (MasterValidation.Validate(request, _options.Text) is { Count: > 0 } errors)
            {
                row.Fail("Import.Row.Invalid", string.Join(" ", errors.Values.SelectMany(v => v)));
            }
            else if (!_accounts.TryAddParty(request))
            {
                row.Status = ImportRowStatus.Duplicate;
                row.Note = new ImportNote("Import.Row.PartyExists");
            }
        }

        private bool TryOpening(ImportRow row, IReadOnlyList<string> cells, out decimal opening, out BalanceSide side)
        {
            (opening, side) = (0, BalanceSide.Debit);
            var receive = _sheet.Cell(cells, ImportField.ToReceive);
            var give = _sheet.Cell(cells, ImportField.ToGive);
            var balance = _sheet.Cell(cells, ImportField.Balance);

            decimal signed = 0;
            foreach (var (text, sign) in new[] { (receive, 1), (give, -1) })
            {
                if (ImportValues.IsBlank(text))
                {
                    continue;
                }

                if (!ImportValues.TryAmount(text, out var amount))
                {
                    return row.Fail("Import.Row.BadAmount", text);
                }

                signed += sign * amount.Value;
            }

            // The two columns win; the balance column is only read when neither has anything.
            if (signed == 0 && !ImportValues.IsBlank(balance))
            {
                var word = ImportValues.Normalize(balance);
                var givenSide = 0;
                foreach (var (suffix, sign) in new[] { ("To Receive", 1), ("Receivable", 1), ("To Give", -1), ("Payable", -1) })
                {
                    if (word.EndsWith(ImportValues.Normalize(suffix), StringComparison.Ordinal))
                    {
                        givenSide = sign;
                        balance = balance.Replace(suffix, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
                        break;
                    }
                }

                if (!ImportValues.TryAmount(balance, out var amount))
                {
                    return row.Fail("Import.Row.BadAmount", balance);
                }

                var negative = givenSide != 0 ? givenSide < 0 : amount.DrCr == 'C' || amount.Negative;
                signed = negative ? -amount.Value : amount.Value;
            }

            opening = Math.Abs(signed);
            side = signed < 0 ? BalanceSide.Credit : BalanceSide.Debit;
            return true;
        }

        // ---------------- Entries ----------------

        private void AddEntry(ImportRow row, IReadOnlyList<string> cells)
        {
            var dateText = _sheet.Cell(cells, ImportField.Date);
            var typeText = _sheet.Cell(cells, ImportField.Type);
            var hash = typeText.IndexOf('#'); // "Payment In #12" carries the voucher number
            if (hash > 0)
            {
                typeText = typeText[..hash].Trim();
            }

            var remarks = _sheet.Cell(cells, ImportField.Remarks);
            if (new[] { typeText, remarks, _sheet.Cell(cells, ImportField.Name), dateText }
                .Any(v => OpeningWords.Contains(ImportValues.Normalize(v))))
            {
                row.Skip("Import.Row.Opening");
                return;
            }

            // A total line has no date; "जम्मा" on a dated row means a deposit, not a total.
            if (dateText.Length == 0
                    ? !_sheet.HasAmount(cells) || cells.Take(3).Any(v => TotalWords.Contains(ImportValues.Normalize(v)))
                    : TotalWords.Contains(ImportValues.Normalize(dateText)))
            {
                row.Skip("Import.Row.NotData");
                return;
            }

            // The type word first, so an unsupported kind is reported as that and not as a missing value.
            TransactionType? type = null;
            if (typeText.Length > 0 && !TryType(row, typeText, out type))
            {
                return;
            }

            if (dateText.Length == 0)
            {
                row.Fail("Import.Row.NoDate");
                return;
            }

            if (!_sheet.TryDate(row, dateText, out var date))
            {
                return;
            }

            row.Date = date;
            if (date > _today)
            {
                row.Fail("Import.Row.FutureDate");
                return;
            }

            if (!_sheet.TryMoney(row, cells, out var amount, out var moneyIn))
            {
                return;
            }

            row.Amount = amount;
            if (!PostingRules.IsValidAmount(amount))
            {
                row.Fail("Import.Row.BadAmount", amount);
                return;
            }

            // The chosen type fills gaps only: it never turns money the file shows coming in into money going out.
            if (type is null && _options.DefaultType is { } preset && (moneyIn is null || moneyIn == IsMoneyIn(preset)))
            {
                type = preset;
            }

            if (_options.Kind == ImportKind.Statement)
            {
                AddStatementLine(row, cells, date, amount, moneyIn, type);
            }
            else
            {
                AddListedEntry(row, cells, date, amount, moneyIn, type);
            }
        }

        /// <summary>A row of a many-party report: the row says its own type, party and payment method.</summary>
        private void AddListedEntry(
            ImportRow row, IReadOnlyList<string> cells, DateOnly date, decimal amount, bool? moneyIn, TransactionType? type)
        {
            var name = _sheet.Cell(cells, ImportField.Name);
            var category = _sheet.Cell(cells, ImportField.Category);
            type ??= moneyIn switch
            {
                true => name.Length > 0 ? PaymentIn : OtherIncome,
                false => name.Length > 0 ? PaymentOut : Expense,
                null when _accounts.HasCategory("Expense", category) => Expense,
                null when _accounts.HasCategory("Income", category) => OtherIncome,
                null => null,
            };

            if (type is not { } chosen)
            {
                row.Fail("Import.Row.NoType");
                return;
            }

            row.Type = chosen;
            ImportAccount? from;
            ImportAccount? to;
            string? extraRemark = null;
            if (chosen == TransferMoney)
            {
                from = _accounts.MoneyAccount(row, _sheet.Cell(cells, ImportField.Account));
                to = from is null ? null : _accounts.MoneyAccount(row, _sheet.Cell(cells, ImportField.ToAccount));
            }
            else
            {
                var money = _accounts.MoneyAccount(row, _sheet.Cell(cells, ImportField.Account));
                if (money is null)
                {
                    return;
                }

                var other = chosen is PaymentIn or PaymentOut
                    ? _accounts.Party(row, name)
                    : _accounts.Head(row, category.Length > 0 ? category : name, chosen == Expense, out extraRemark);
                (from, to) = chosen is PaymentOut or Expense ? (money, other) : (other, money);
            }

            if (from is null || to is null || !Finish(row, cells, chosen, date, amount, from, to, extraRemark))
            {
                return;
            }

            _matches.MatchEntry(row, date, chosen, amount, from.Id, to.Id);
        }

        /// <summary>A line of one account's statement: the chosen account is always one side.</summary>
        private void AddStatementLine(
            ImportRow row, IReadOnlyList<string> cells, DateOnly date, decimal amount, bool? moneyIn, TransactionType? type)
        {
            if (type == TransferMoney)
            {
                row.Skip("Import.Row.StatementTransfer");
                return;
            }

            // The type word may give the direction when the amounts don't.
            moneyIn ??= type is { } given ? IsMoneyIn(given) : null;
            if (moneyIn is not { } isIn)
            {
                row.Fail("Import.Row.NoDirection");
                return;
            }

            if (type is { } stated && IsMoneyIn(stated) != isIn)
            {
                row.Fail("Import.Row.DirectionClash");
                return;
            }

            ImportAccount? from;
            ImportAccount? to;
            string? extraRemark = null;
            var byAccountOnly = false;
            if (_accounts.StatementParty is { } party)
            {
                if (_accounts.MoneyAccount(row, _sheet.Cell(cells, ImportField.Account)) is not { } money)
                {
                    return;
                }

                row.Type = isIn ? PaymentIn : PaymentOut;
                (from, to) = isIn ? (party, money) : (money, party);
            }
            else if (_accounts.StatementAccount is { } account)
            {
                var name = _sheet.Cell(cells, ImportField.Name);
                ImportAccount? other;

                // A name that is no known party is only a payer's name on a bank statement, unless parties may be added.
                var usesParty = type is PaymentIn or PaymentOut
                    || (type is null && name.Length > 0 && (_accounts.HasParty(name) || _options.AddMissingParties));
                if (usesParty)
                {
                    row.Type = isIn ? PaymentIn : PaymentOut;
                    other = _accounts.Party(row, name);
                }
                else
                {
                    row.Type = isIn ? OtherIncome : Expense;
                    var category = _sheet.Cell(cells, ImportField.Category);
                    other = _accounts.Head(row, category.Length > 0 ? category : name, !isIn, out extraRemark);
                    byAccountOnly = true;
                }

                (from, to) = isIn ? (other, account) : (account, other);
            }
            else
            {
                row.Fail("Import.Row.ChooseStatement");
                return;
            }

            if (from is null || to is null || !Finish(row, cells, row.Type!.Value, date, amount, from, to, extraRemark))
            {
                return;
            }

            if (byAccountOnly)
            {
                _matches.DeferStatement(row, date, amount, isIn);
            }
            else
            {
                _matches.MatchEntry(row, date, row.Type!.Value, amount, from.Id, to.Id);
            }
        }

        private bool Finish(
            ImportRow row, IReadOnlyList<string> cells, TransactionType type, DateOnly date, decimal amount,
            ImportAccount from, ImportAccount to, string? extraRemark)
        {
            var remarks = string.Join(" · ", new[] { extraRemark, _sheet.Cell(cells, ImportField.Remarks) }
                .Where(v => !string.IsNullOrWhiteSpace(v)));
            if (remarks.Length > MasterValidation.RemarksMax)
            {
                remarks = remarks[..(MasterValidation.RemarksMax - 1)] + "…";
                row.Note ??= new ImportNote("Import.Row.RemarksShortened");
            }

            var request = new CreateTransactionRequest(
                type.ToString(), date, amount, from.Id, to.Id,
                MasterValidation.Clean(remarks),
                MasterValidation.Clean(_sheet.Cell(cells, ImportField.ChequeNo) is var cheque && ImportValues.IsBlank(cheque) ? null : cheque),
                Id: Guid.CreateVersion7());

            row.Entry = request;
            row.Title = $"{from.Name} → {to.Name}";
            row.Detail = request.Remarks;

            if (from.Id == to.Id)
            {
                return row.Fail("Import.Row.SameAccount");
            }

            if (MasterValidation.Validate(request, _options.Text) is { Count: > 0 } errors)
            {
                return row.Fail("Import.Row.Invalid", string.Join(" ", errors.Values.SelectMany(v => v)));
            }

            return true;
        }

        // ---------------- Cells ----------------

        private static bool IsMoneyIn(TransactionType type) => type is PaymentIn or OtherIncome;

        private bool TryType(ImportRow row, string text, out TransactionType? type)
        {
            type = null;
            var word = ImportValues.Normalize(text);
            if (_options.TypeChoices.TryGetValue(text, out var choice))
            {
                Remember(text);
                if (choice is null)
                {
                    row.Skip("Import.Row.LeftOut", text);
                    return false;
                }

                type = choice;
                return true;
            }

            if (_options.TypeNames.TryGetValue(word, out var named) && EntryTypes.Contains(named))
            {
                type = named;
                return true;
            }

            if (Words.TryGetValue(word, out var known))
            {
                type = known;
                return true;
            }

            Remember(text);
            if (Unsupported.Contains(word) || _options.TypeNames.ContainsKey(word))
            {
                row.Skip("Import.Row.Unsupported", text);
            }
            else
            {
                row.Fail("Import.Row.UnknownType", text);
            }

            return false;
        }

        private void Remember(string typeWord)
        {
            if (_seenTypes.Add(typeWord))
            {
                _unknownTypes.Add(typeWord);
            }
        }

        private static string Joined(IReadOnlyList<string> cells) => string.Join('|', cells.Select(c => c.Trim()));

        private static string Preview(IReadOnlyList<string> cells) => string.Join(" · ", cells.Where(c => !string.IsNullOrWhiteSpace(c)));

        /// <summary>Spreadsheets add ".0" to numbers, and exports join several numbers; keep what the app accepts.</summary>
        private static string? CleanPhone(string value)
        {
            var phone = ImportValues.AsciiDigits(value).Trim();
            if (phone.EndsWith(".0", StringComparison.Ordinal))
            {
                phone = phone[..^2];
            }

            return ImportValues.IsBlank(phone) ? null : phone;
        }
    }
}
