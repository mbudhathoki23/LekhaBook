using RudhraLekha.Contracts;

namespace RudhraLekha.Application.Import;

internal sealed record ImportAccount(Guid Id, string Name, bool IsNewParty = false);

/// <summary>Indexes the original books once and tracks parties introduced by earlier rows in this preview.</summary>
internal sealed class ImportAccounts
{
    private readonly ImportOptions _options;
    private readonly List<SavePartyRequest> _newParties = [];
    private readonly Dictionary<string, ImportAccount> _parties = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImportAccount> _accounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImportAccount> _categories = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _builtInCategories = new(StringComparer.OrdinalIgnoreCase);

    private readonly ImportAccount? _defaultMoney;
    private readonly ImportAccount? _defaultExpense;
    private readonly ImportAccount? _defaultIncome;

    public ImportAccounts(ImportOptions options, ImportBooks books)
    {
        _options = options;
        foreach (var party in books.Parties)
        {
            var named = new ImportAccount(party.Id, party.Name);
            _parties.TryAdd(Key(party.Name), named);
            if (party.Id == options.StatementAccountId) StatementParty ??= named;
        }

        foreach (var account in books.Accounts)
        {
            var named = new ImportAccount(account.Id, account.Name);
            _accounts.TryAdd(Key(account.Name), named);
            if (account.Id == options.StatementAccountId) StatementAccount ??= named;
            if (account.Id == options.DefaultMoneyAccountId) _defaultMoney ??= named;
        }

        foreach (var category in books.Categories)
        {
            var key = $"{category.Type}:{Key(category.Name)}";
            if (category.BuiltIn)
            {
                _builtInCategories.Add(key);
                continue;
            }

            var named = new ImportAccount(category.Id, category.Name);
            _categories.TryAdd(key, named);
            if (category.Type == "Expense" && category.Id == options.DefaultExpenseId) _defaultExpense ??= named;
            if (category.Type == "Income" && category.Id == options.DefaultIncomeId) _defaultIncome ??= named;
        }
    }

    public ImportAccount? StatementParty { get; }

    public ImportAccount? StatementAccount { get; }

    public IReadOnlyList<SavePartyRequest> NewParties => _newParties;

    public bool HasParty(string name) => _parties.ContainsKey(Key(name));

    /// <summary>Whether the name says what kind of entry a row is. A built-in category does, though the row can't use it.</summary>
    public bool HasCategory(string type, string name) =>
        $"{type}:{Key(name)}" is var key && (_categories.ContainsKey(key) || _builtInCategories.Contains(key));

    public bool TryAddParty(SavePartyRequest request) =>
        _parties.TryAdd(Key(request.Name), new ImportAccount(request.Id!.Value, request.Name));

    public ImportAccount? MoneyAccount(ImportRow row, string name)
    {
        if (name.Length > 0)
        {
            if (_accounts.TryGetValue(Key(name), out var account))
            {
                return account;
            }

            row.Fail("Import.Row.NoAccountNamed", name);
            return null;
        }

        if (_defaultMoney is { } fallback)
        {
            return fallback;
        }

        row.Fail("Import.Row.ChooseAccount");
        return null;
    }

    public ImportAccount? Party(ImportRow row, string name)
    {
        if (name.Length == 0)
        {
            row.Fail("Import.Row.NoParty");
            return null;
        }

        if (_parties.TryGetValue(Key(name), out var party))
        {
            if (party.IsNewParty)
            {
                row.NewPartyId = party.Id;
                row.Note ??= new ImportNote("Import.Row.NewParty", party.Name);
            }

            return party;
        }

        if (!_options.AddMissingParties)
        {
            row.Fail("Import.Row.NoPartyNamed", name);
            return null;
        }

        var request = new SavePartyRequest(name, _options.DefaultPartyType.ToString(), Id: Guid.CreateVersion7());
        if (MasterValidation.Validate(request, _options.Text) is { Count: > 0 } errors)
        {
            row.Fail("Import.Row.Invalid", string.Join(" ", errors.Values.SelectMany(v => v)));
            return null;
        }

        _newParties.Add(request);
        var added = new ImportAccount(request.Id!.Value, name, IsNewParty: true);
        _parties[Key(name)] = added;
        row.NewPartyId = added.Id;
        row.Note = new ImportNote("Import.Row.NewParty", name);
        return added;
    }

    /// <summary>
    /// The expense or income head named by the row, else the chosen default; a name that matched no head is kept
    /// in the remarks. A row that named a built-in category, which only documents post to (D53), says so.
    /// </summary>
    public ImportAccount? Head(ImportRow row, string name, bool expense, out string? extraRemark)
    {
        extraRemark = null;
        var type = expense ? "Expense" : "Income";
        var key = $"{type}:{Key(name)}";
        if (_categories.TryGetValue(key, out var head))
        {
            return head;
        }

        var fallback = expense ? _defaultExpense : _defaultIncome;
        if (fallback is null)
        {
            row.Fail("Import.Row.ChooseCategory");
            return null;
        }

        extraRemark = name.Length > 0 ? name : null;
        if (_builtInCategories.Contains(key)) row.Note = new ImportNote("Import.Row.BuiltInCategory", name, fallback.Name);
        return fallback;
    }

    /// <summary>Names match ignoring case and extra spaces.</summary>
    private static string Key(string name) => string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
