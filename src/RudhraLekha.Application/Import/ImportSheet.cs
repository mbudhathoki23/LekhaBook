namespace RudhraLekha.Application.Import;

/// <summary>Column mapping, date order and signed-amount detection are shared by all rows in one sheet.</summary>
internal sealed class ImportSheet
{
    private readonly Dictionary<ImportField, int> _columns = [];
    private readonly ImportOptions _options;
    private readonly ImportDateOrder _order;
    private readonly IReadOnlyList<IReadOnlyList<string>> _rows;
    private bool? _signedAmounts;

    public ImportSheet(IReadOnlyList<IReadOnlyList<string>> rows, ImportOptions options)
    {
        _rows = rows;
        _options = options;
        for (var i = 0; i < options.Columns.Count; i++)
        {
            _columns.TryAdd(options.Columns[i], i);
        }

        _order = options.DateOrder != ImportDateOrder.Auto
            ? options.DateOrder
            : ImportValues.DetectOrder(rows.Skip(options.HeaderRow + 1).Select(r => Cell(r, ImportField.Date)));
    }

    public string Cell(IReadOnlyList<string> cells, ImportField field) =>
        _columns.TryGetValue(field, out var index) && index < cells.Count ? cells[index].Trim() : string.Empty;

    public bool TryDate(ImportRow row, string text, out DateOnly date) =>
        ImportValues.TryDate(text, _options.Calendar, _order, out date) || row.Fail("Import.Row.BadDate", text);

    public bool HasAmount(IReadOnlyList<string> cells) =>
        new[] { ImportField.Amount, ImportField.MoneyIn, ImportField.MoneyOut }
            .Any(f => !ImportValues.IsBlank(Cell(cells, f)));

    /// <summary>
    /// The amount, and the direction when the file says it: separate in and out columns, or a minus sign or
    /// Dr/Cr in a single amount column.
    /// </summary>
    public bool TryMoney(ImportRow row, IReadOnlyList<string> cells, out decimal amount, out bool? moneyIn)
    {
        (amount, moneyIn) = (0, null);
        var read = new Dictionary<ImportField, ImportAmount>();
        foreach (var field in new[] { ImportField.MoneyIn, ImportField.MoneyOut, ImportField.Amount })
        {
            var text = Cell(cells, field);
            if (ImportValues.IsBlank(text))
            {
                continue;
            }

            if (!ImportValues.TryAmount(text, out var value))
            {
                return row.Fail("Import.Row.BadAmount", text);
            }

            if (value.Value != 0)
            {
                read[field] = value;
            }
        }

        if (read.ContainsKey(ImportField.MoneyIn) && read.ContainsKey(ImportField.MoneyOut))
        {
            return row.Fail("Import.Row.BothDirections");
        }

        if (read.TryGetValue(ImportField.MoneyIn, out var money))
        {
            (amount, moneyIn) = (money.Value, !money.Negative);
        }
        else if (read.TryGetValue(ImportField.MoneyOut, out money))
        {
            (amount, moneyIn) = (money.Value, money.Negative);
        }
        else if (read.TryGetValue(ImportField.Amount, out money))
        {
            amount = money.Value;
            moneyIn = money.DrCr switch
            {
                'C' => true,
                'D' => false,
                _ => money.Negative ? false : SignedAmounts ? true : null,
            };
        }
        else
        {
            return row.Fail("Import.Row.NoAmount");
        }

        if (_options.SwapInOut)
        {
            moneyIn = !moneyIn;
        }

        return true;
    }

    /// <summary>An amount column with some negative values is signed, so the positive ones are money in.</summary>
    private bool SignedAmounts => _signedAmounts ??= _rows.Skip(_options.HeaderRow + 1)
        .Any(r => ImportValues.TryAmount(Cell(r, ImportField.Amount), out var a) && a.Negative);
}
