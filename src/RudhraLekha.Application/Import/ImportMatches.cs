using RudhraLekha.Domain;

namespace RudhraLekha.Application.Import;

/// <summary>One posted entry can account for at most one duplicate row in the file.</summary>
internal sealed class ImportMatches
{
    private readonly Dictionary<(DateOnly, TransactionType, decimal, Guid, Guid), int> _entries = [];
    private readonly Dictionary<StatementKey, int> _statement = [];
    private readonly List<(ImportRow Row, StatementKey Key)> _unmatched = [];
    private readonly Guid? _statementAccountId;

    private readonly record struct StatementKey(DateOnly Date, decimal Amount, bool MoneyIn);

    public ImportMatches(ImportBooks books, ImportOptions options)
    {
        if (options.Kind == ImportKind.Parties) return;

        _statementAccountId = options.Kind == ImportKind.Statement ? options.StatementAccountId : null;
        foreach (var entry in books.Entries)
        {
            if (entry.Status != nameof(TransactionStatus.Posted) || !Enum.TryParse<TransactionType>(entry.Type, out var type))
            {
                continue;
            }

            var key = (entry.Date, type, entry.Amount, entry.FromAccountId, entry.ToAccountId);
            _entries[key] = _entries.GetValueOrDefault(key) + 1;
            if (StatementSide(entry.FromAccountId, entry.ToAccountId) is { } moneyIn)
            {
                var side = new StatementKey(entry.Date, entry.Amount, moneyIn);
                _statement[side] = _statement.GetValueOrDefault(side) + 1;
            }
        }
    }

    public void MatchEntry(ImportRow row, DateOnly date, TransactionType type, decimal amount, Guid from, Guid to)
    {
        var key = (date, type, amount, from, to);
        if (!Take(_entries, key)) return;

        MarkDuplicate(row);
        if (StatementSide(from, to) is { } moneyIn)
        {
            Take(_statement, new StatementKey(date, amount, moneyIn));
        }
    }

    // The recorded category may differ. Reserve exact matches first, even if they appear later in the file.
    public void DeferStatement(ImportRow row, DateOnly date, decimal amount, bool moneyIn) =>
        _unmatched.Add((row, new StatementKey(date, amount, moneyIn)));

    public void MatchRemaining()
    {
        foreach (var (row, key) in _unmatched)
        {
            if (Take(_statement, key)) MarkDuplicate(row);
        }
    }

    private bool? StatementSide(Guid from, Guid to) =>
        to == _statementAccountId ? true : from == _statementAccountId ? false : null;

    private static bool Take<TKey>(Dictionary<TKey, int> counts, TKey key) where TKey : notnull
    {
        if (!counts.TryGetValue(key, out var left) || left == 0) return false;
        counts[key] = left - 1;
        return true;
    }

    private static void MarkDuplicate(ImportRow row)
    {
        row.Status = ImportRowStatus.Duplicate;
        row.Note = new ImportNote("Import.Row.EntryExists");
    }
}
