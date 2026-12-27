using System.Diagnostics;
using Microsoft.AspNetCore.Components.Forms;
using MudBlazor;
using RudhraLekha.Application.Import;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Pages.Import;

public partial class ImportData
{
    private const int PageSize = 100;
    private const string LeaveOut = "skip";

    private ImportKind _kind;
    private bool _reading;
    private bool _saving;
    private string? _error;
    private int _inputVersion;

    private ImportFileDto? _file;
    private string? _fileName;
    private ImportBooks? _books;
    private int _table;
    private ImportOptions _options = new();
    private ImportPlan _plan = ImportPlan.Empty;
    private string _show = "all";
    private int _pages = 1;

    private bool? _finished;
    private int _done;
    private int _total;
    private CancellationTokenSource? _cancel;

    private bool _confirming;
    private bool _disposed;
    private (Guid Company, Guid? User) _previewOwner;
    private (Guid Company, Guid? User) CurrentOwner => (Session.CurrentCompany?.CompanyId ?? Guid.Empty, Session.Me?.UserId);
    private bool IsCurrent => !_disposed && _previewOwner == CurrentOwner;
    private Dictionary<ImportRowStatus, int> _counts = [];

    private IEnumerable<PartyType> PartyTypes =>
        Enum.GetValues<PartyType>().Where(t => Session.Can(MasterRules.PartyPermission(t, EntryAction.Create)));

    private bool CanParties => PartyTypes.Any();

    private bool CanEntries => Session.Can(Permission.AccountsView)
        && ImportPlanner.EntryTypes.Any(t => Session.Can(EntryRules.PermissionFor(t, EntryAction.Create)));

    /// <summary>Choices are fixed while saving, and afterwards, so a retry saves exactly the same rows.</summary>
    private bool Locked => _confirming || _saving || _finished is not null;

    private IReadOnlyList<IReadOnlyList<string>> Rows => _file!.Tables[_table].Rows;

    private IEnumerable<ImportRow> Shown =>
        _show == "all" ? _plan.Rows : _plan.Rows.Where(r => r.Status.ToString() == _show);

    private int ToSave => _plan.Rows.Count(r => r.Selected && !r.Saved);

    private int Saved => _plan.Rows.Count(r => r.Saved);

    private int Failed => _plan.Rows.Count(r => r.SaveError is not null);

    private double Progress => _total == 0 ? 0 : _done * 100d / _total;

    protected override void OnInitialized()
    {
        _kind = CanParties ? ImportKind.Parties : ImportKind.Entries;
        Session.Changed += SessionChanged;
    }

    private void SessionChanged(object? sender, EventArgs args)
    {
        if (_disposed || IsCurrent) return;
        _ = InvokeAsync(() =>
        {
            if (_disposed) return;
            _cancel?.Cancel();
            Reset();
            StateHasChanged();
        });
    }

    private void ResetPage() => _pages = 1;

    private void ChangeKind(ImportKind kind)
    {
        _kind = kind;
        if (_file is not null)
        {
            Detect();
        }
    }

    private async Task OnFileSelected(InputFileChangeEventArgs e)
    {
        if (_reading || _saving || _confirming || _disposed) return;
        var file = e.File;
        Clear();
        if (file.Size > ImportLimits.MaxFileBytes)
        {
            _error = Loc["Import.FileTooLarge"];
            return;
        }

        _previewOwner = CurrentOwner;
        var company = _previewOwner.Company;
        using var readCancellation = new CancellationTokenSource();
        _cancel = readCancellation;
        _reading = true;
        try
        {
            await using var stream = file.OpenReadStream(ImportLimits.MaxFileBytes);
            var read = await Importer.ReadFileAsync(company, stream, file.Name, readCancellation.Token);
            if (!IsCurrent || readCancellation.IsCancellationRequested) return;
            if (!read.Ok || read.Value?.Tables is not { Count: > 0 })
            {
                _error = read.Error ?? Loc["Import.CouldNotRead"];
                return;
            }

            // Read afresh for every file, so rows saved by an earlier import show up as already there.
            if (await LoadBooksAsync(company) is not { } books || !IsCurrent || readCancellation.IsCancellationRequested)
            {
                return;
            }

            (_file, _fileName, _books) = (read.Value, file.Name, books);
            _options = new ImportOptions
            {
                DefaultPartyType = PartyTypes.FirstOrDefault(),
                AddMissingParties = CanParties,
                DefaultMoneyAccountId = books.Accounts.Count == 0 ? null
                    : (books.Accounts.FirstOrDefault(a => a.Type == "Cash") ?? books.Accounts[0]).Id,
                DefaultExpenseId = DefaultHead(books, "Expense", "General"),
                DefaultIncomeId = DefaultHead(books, "Income", null),
            };
            // The sheet with the most rows is the likely data sheet.
            _table = Enumerable.Range(0, _file.Tables.Count).MaxBy(i => _file.Tables[i].Rows.Count);
            Detect();
        }
        catch (OperationCanceledException) when (readCancellation.IsCancellationRequested)
        {
            // The preview no longer belongs to the active page.
        }
        catch (IOException)
        {
            if (IsCurrent) _error = Loc["Import.CouldNotRead"];
        }
        finally
        {
            _cancel = null;
            _reading = false;
        }
    }

    private static Guid? DefaultHead(ImportBooks books, string type, string? preferred)
    {
        var heads = books.Categories.Where(c => c.Type == type).ToList();
        return heads.Count == 0 ? null : (heads.FirstOrDefault(c => c.Name == preferred) ?? heads[0]).Id;
    }

    /// <summary>What the rows are checked against; null (with the error shown) when it can't be loaded.</summary>
    private async Task<ImportBooks?> LoadBooksAsync(Guid company)
    {
        List<PartyDto> parties = [];
        List<MoneyAccountDto> accounts = [];
        List<CategoryDto> categories = [];

        if (Session.Can(Permission.CustomersView) || Session.Can(Permission.SuppliersView))
        {
            var result = await Data.GetPartiesAsync(company);
            if (!Ok(result))
            {
                return null;
            }
            parties = result.Value!;
        }

        if (Session.Can(Permission.AccountsView))
        {
            var result = await Data.GetMoneyAccountsAsync(company);
            if (!Ok(result))
            {
                return null;
            }
            accounts = result.Value!;
        }

        if (Session.Can(Permission.IncomeExpenseView))
        {
            var result = await Data.GetCategoriesAsync(company);
            if (!Ok(result))
            {
                return null;
            }
            categories = result.Value!.Where(c => !c.BuiltIn).ToList();
        }

        var transactions = await Data.GetTransactionsAsync(company);
        if (!Ok(transactions))
        {
            return null;
        }

        var details = await Companies.GetCompanyAsync(company);
        if (!Ok(details))
        {
            return null;
        }

        return new ImportBooks(parties, accounts, categories, transactions.Value!, CompanyClock.Today(details.Value!.TimeZoneId, TimeProvider.System));
    }

    private bool Ok<T>(ApiResult<T> result)
    {
        if (!IsCurrent || _cancel?.IsCancellationRequested == true) return false;
        if (result.Ok && result.Value is not null) return true;
        _error = result.Error ?? Loc["Import.CouldNotRead"];
        return false;
    }

    /// <summary>Guesses the heading row and columns again, for a new file, sheet or kind of import.</summary>
    private void Detect()
    {
        var header = ImportColumns.DetectHeaderRow(Rows, _kind, HeaderWords());
        SetHeaderRow(header, _options with { Kind = _kind, TypeChoices = new Dictionary<string, TransactionType?>() });
    }

    private void SetHeaderRow(int header, ImportOptions options)
    {
        var width = Rows.Count == 0 ? 0 : Rows.Max(r => r.Count);
        var guessed = header >= 0 ? ImportColumns.Guess(Rows[header], _kind, HeaderWords()) : [];
        Change(options with
        {
            HeaderRow = header,
            Columns = Enumerable.Range(0, width).Select(i => i < guessed.Count ? guessed[i] : ImportField.Skip).ToArray(),
        });
    }

    private void ChangeTable(int table)
    {
        _table = table;
        Detect();
    }

    private void ChangeHeaderRow(int header) => SetHeaderRow(header, _options);

    private void ChangeColumn(int column, ImportField field)
    {
        var columns = _options.Columns.ToArray();
        // A field comes from one column, so it moves here from wherever it was.
        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i] == field && field != ImportField.Skip)
            {
                columns[i] = ImportField.Skip;
            }
        }

        columns[column] = field;
        Change(_options with { Columns = columns });
    }

    private string ChoiceOf(string word) =>
        _options.TypeChoices.TryGetValue(word, out var type) ? type?.ToString() ?? LeaveOut : "";

    private void ChooseType(string word, string choice)
    {
        var choices = new Dictionary<string, TransactionType?>(_options.TypeChoices);
        if (choice.Length == 0)
        {
            choices.Remove(word);
        }
        else
        {
            choices[word] = choice == LeaveOut ? null : Enum.Parse<TransactionType>(choice);
        }

        Change(_options with { TypeChoices = choices });
    }

    private void Change(ImportOptions options)
    {
        _options = options with
        {
            TypeNames = TypeWords(),
            Text = (key, args) => Loc[key, args],
        };
        _plan = ImportPlanner.Build(Rows, _options, _books!);
        _counts = _plan.Rows.CountBy(row => row.Status).ToDictionary();
        _pages = 1;
    }

    /// <summary>This app's own headings in the screen's language, so its exports can be read back.</summary>
    private Dictionary<string, ImportField> HeaderWords()
    {
        var words = new Dictionary<string, ImportField>();
        void Add(string key, ImportField field) => words[ImportValues.Normalize(Loc[key])] = field;

        Add("Common.Date", ImportField.Date);
        Add("Common.Name", ImportField.Name);
        Add("Common.Party", ImportField.Name);
        Add("Common.Phone", ImportField.Phone);
        Add("Common.Email", ImportField.Email);
        Add("Common.Category", ImportField.Category);
        Add("Common.Amount", ImportField.Amount);
        Add("Common.Remarks", ImportField.Remarks);
        Add("PublicReport.Details", ImportField.Remarks);
        Add("Common.Balance", ImportField.Balance);
        Add("PartySide.ToReceive", ImportField.ToReceive);
        Add("PartySide.ToGive", ImportField.ToGive);
        Add("Ledger.GaveAdded", ImportField.MoneyOut);
        Add("Ledger.GotReduced", ImportField.MoneyIn);
        Add("Accounts.Detail.MoneyIn", ImportField.MoneyIn);
        Add("Accounts.Detail.MoneyOut", ImportField.MoneyOut);
        Add("Transactions.Form.ChequeNoLabel", ImportField.ChequeNo);
        Add("Transactions.Form.PaymentMethod", ImportField.Account);
        return words;
    }

    private Dictionary<string, TransactionType> TypeWords()
    {
        var words = new Dictionary<string, TransactionType>();
        foreach (var type in Enum.GetValues<TransactionType>())
        {
            words[ImportValues.Normalize(TypeName(type))] = type;
        }

        return words;
    }

    private async Task ImportAsync()
    {
        if (_saving || _confirming || !IsCurrent || ToSave == 0) return;

        var plan = _plan;
        var company = _previewOwner.Company;
        var count = ToSave;
        var message = _kind == ImportKind.Parties
            ? Loc["Import.ConfirmParties", count, Session.CompanyName ?? ""]
            : Loc["Import.ConfirmMessage", count, plan.PendingPartyCount(), Session.CompanyName ?? ""];

        _confirming = true;
        try
        {
            var confirmed = await Dialogs.ShowMessageBoxAsync(
                Loc["Import.ConfirmTitle"], message, yesText: Loc["Import.Title"], cancelText: Loc["Common.Cancel"]);
            if (confirmed != true || !IsCurrent || !ReferenceEquals(_plan, plan)) return;
        }
        finally
        {
            _confirming = false;
        }

        using var cancellation = new CancellationTokenSource();
        _cancel = cancellation;
        (_saving, _finished, _done, _total) = (true, null, 0, count);
        var lastRender = Stopwatch.GetTimestamp();
        try
        {
            var finished = await ImportRunner.RunAsync(
                plan,
                async party => Reply(await Data.AddPartyAsync(company, party)),
                async entry => Reply(await Data.AddTransactionAsync(company, entry)),
                ReportProgress,
                cancellation.Token);
            if (IsCurrent && ReferenceEquals(_plan, plan)) _finished = finished;
        }
        finally
        {
            _cancel = null;
            _saving = false;
        }

        void ReportProgress()
        {
            _done++;
            // Re-rendering the entire preview for every local write can take longer than saving the rows.
            if (IsCurrent && Stopwatch.GetElapsedTime(lastRender) >= TimeSpan.FromMilliseconds(100))
            {
                lastRender = Stopwatch.GetTimestamp();
                StateHasChanged();
            }
        }
    }

    /// <summary>A lost connection, an expired sign-in or a failing server would fail every later row too.</summary>
    private static ImportReply Reply<T>(ApiResult<T> result) =>
        result.Ok ? new ImportReply() : new ImportReply(result.Error, result.IsNetworkError || result.StatusCode is 401 or >= 500);

    private void Reset()
    {
        Clear();
        _inputVersion++;
    }

    private void Clear()
    {
        (_file, _fileName, _books, _error, _finished) = (null, null, null, null, null);
        _plan = ImportPlan.Empty;
        _show = "all";
        _pages = 1;
    }

    private int Count(ImportRowStatus status) => _counts.GetValueOrDefault(status);

    private string TypeName(TransactionType type) => Loc[MasterLabels.TransactionType(type.ToString())];

    private string AmountText(ImportRow row)
    {
        if (row.Amount is not { } amount)
        {
            return "";
        }

        if (_kind != ImportKind.Parties || amount == 0)
        {
            return Money.Format(amount);
        }

        return $"{Money.Format(Math.Abs(amount))} {Loc[amount > 0 ? "PartySide.ToReceive" : "PartySide.ToGive"]}";
    }

    private string ColumnTitle(int column)
    {
        var header = _options.HeaderRow >= 0 && column < Rows[_options.HeaderRow].Count ? Rows[_options.HeaderRow][column] : "";
        return header.Length > 0 ? Short(header) : Loc["Import.Column", column + 1];
    }

    /// <summary>The first value found under the heading, to show what the column holds.</summary>
    private string? Sample(int column) =>
        Rows.Skip(_options.HeaderRow + 1).Where(r => column < r.Count && r[column].Length > 0).Select(r => Short(r[column])).FirstOrDefault();

    private static string Short(string text) => text.Length <= 60 ? text : text[..59] + "…";

    private static string FieldKey(ImportField field) => field switch
    {
        ImportField.Date => "Common.Date",
        ImportField.Name => "Common.Party",
        ImportField.PartyType => "Import.Field.PartyType",
        ImportField.Phone => "Common.Phone",
        ImportField.Email => "Common.Email",
        ImportField.Address => "Parties.Form.AddressLabel",
        ImportField.Pan => "Parties.Form.PanLabel",
        ImportField.Balance => "Common.Balance",
        ImportField.ToReceive => "PartySide.ToReceive",
        ImportField.ToGive => "PartySide.ToGive",
        ImportField.Type => "Import.Field.Type",
        ImportField.Amount => "Common.Amount",
        ImportField.MoneyIn => "Accounts.Detail.MoneyIn",
        ImportField.MoneyOut => "Accounts.Detail.MoneyOut",
        ImportField.Account => "Transactions.Form.PaymentMethod",
        ImportField.ToAccount => "Import.Field.ToAccount",
        ImportField.Category => "Common.Category",
        ImportField.Remarks => "Common.Remarks",
        ImportField.ChequeNo => "Transactions.Form.ChequeNoLabel",
        _ => "Import.Field.Skip",
    };

    public void Dispose()
    {
        _disposed = true;
        Session.Changed -= SessionChanged;
        _cancel?.Cancel();
        GC.SuppressFinalize(this);
    }
}
