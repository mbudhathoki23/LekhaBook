using Microsoft.AspNetCore.Components;
using MudBlazor;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Pages.Transactions;

public partial class TransactionForm
{
    /// <summary>The entry types this form can record. Add/Reduce Money and party adjustments get their own screens.</summary>
    private static readonly TransactionType[] FormTypes =
    [
        TransactionType.PaymentIn, TransactionType.PaymentOut, TransactionType.Expense,
        TransactionType.OtherIncome, TransactionType.TransferMoney,
    ];

    /// <summary>Whether this form can record and edit entries of <paramref name="type"/>.</summary>
    internal static bool Records(TransactionType type) => FormTypes.Contains(type);

    private bool _uploading;

    private List<PartyDto> _parties = [];
    private List<MoneyAccountDto> _accounts = [];
    private List<CategoryDto> _categories = [];
    private TransactionAttachments? _files;
    private TransactionDto? _existing;

    private TransactionType _type = TransactionType.PaymentIn;
    private Choice? _first;  // party, category or "from" account
    private Choice? _second; // payment method or "to" account
    private decimal? _amount;
    private DateTime? _date = DateTime.Today;
    private string? _remarks;
    private string? _chequeNo;
    private DateTime? _chequeDate;
    private DateField? _dateField;
    private DateField? _chequeDateField;

    [Parameter]
    public Guid? TransactionId { get; set; }

    [SupplyParameterFromQuery(Name = "type")]
    public string? TypeQuery { get; set; }

    /// <summary>"attachments" opens the entry at its attachments, from the list's swipe action.</summary>
    [SupplyParameterFromQuery(Name = "show")]
    public string? ShowQuery { get; set; }

    private bool OpensAtAttachments => ShowQuery == "attachments";

    protected override Guid? RecordId => TransactionId;

    private Guid CurrentCompanyId => Session.CurrentCompany?.CompanyId ?? Guid.Empty;

    private string Title => IsNew ? Loc["Transactions.Add"] : Loc["Transactions.Form.EditTitle", Label(_type)];

    private List<TransactionType> OfferedTypes =>
        FormTypes.Where(t => Session.Can(EntryRules.PermissionFor(t, EntryAction.Create))).ToList();

    private bool CanEdit => Session.Can(EntryRules.PermissionFor(_type, EntryAction.Edit));

    private bool CanVoid => Session.Can(EntryRules.PermissionFor(_type, EntryAction.Delete));

    /// <summary>The money side is "From" when money leaves: Payment Out and Expense.</summary>
    private bool MoneyIsFrom => _type is TransactionType.PaymentOut or TransactionType.Expense;

    private string FirstLabel => _type switch
    {
        TransactionType.PaymentIn or TransactionType.PaymentOut => Loc["Common.Party"],
        TransactionType.Expense or TransactionType.OtherIncome => Loc["Common.Category"],
        _ => Loc["Transactions.Form.FromAccount"],
    };

    private string SecondLabel => _type == TransactionType.TransferMoney
        ? Loc["Transactions.Form.ToAccount"]
        : Loc["Transactions.Form.PaymentMethod"];

    private string FirstKey => MoneyIsFrom ? "toAccountId" : "fromAccountId";

    private string SecondKey => MoneyIsFrom ? "fromAccountId" : "toAccountId";

    private bool ShowCheque =>
        !string.IsNullOrEmpty(_chequeNo)
        || _accounts.Any(a => a.Type == "Cheque" && (a.Id == _second?.Id || (_type == TransactionType.TransferMoney && a.Id == _first?.Id)));

    /// <summary>Choices for one side of the entry, from what the posting rules allow there.</summary>
    private IEnumerable<Choice> ChoicesFor(PostingRules.AccountRole role) => role switch
    {
        PostingRules.AccountRole.Party => _parties.Select(p => new Choice(p.Id, p.Name, p.Balance, IsParty: true)),
        PostingRules.AccountRole.Money => _accounts.Select(a => new Choice(a.Id, a.Name, a.Balance)),
        PostingRules.AccountRole.Income => _categories.Where(c => c.Type == "Income").Select(c => new Choice(c.Id, c.Name)),
        PostingRules.AccountRole.Expense => _categories.Where(c => c.Type == "Expense").Select(c => new Choice(c.Id, c.Name)),
        _ => [],
    };

    private IEnumerable<Choice> FirstChoices =>
        ChoicesFor(MoneyIsFrom ? PostingRules.RolesFor(_type).To : PostingRules.RolesFor(_type).From);

    private IEnumerable<Choice> SecondChoices =>
        ChoicesFor(MoneyIsFrom ? PostingRules.RolesFor(_type).From : PostingRules.RolesFor(_type).To);

    private string Label(TransactionType type) => Loc[MasterLabels.TransactionType(type.ToString())];

    /// <summary>The balance without its "Balance:" prefix, e.g. "Rs. 500" or "Rs. 500 To Receive" for a party.</summary>
    private string? BalanceDetail(Choice? choice) => choice?.Balance is not { } balance ? null
        : !choice.IsParty ? Money.Format(balance)
        : $"{Money.Format(Math.Abs(balance))} {Loc[MasterLabels.PartySide(balance).LabelKey]}";

    private string? BalanceText(Choice? choice) =>
        BalanceDetail(choice) is { } detail ? Loc["Transactions.Form.Balance", detail].Value : null;

    private string ItemText(Choice choice) =>
        BalanceDetail(choice) is { } detail ? $"{choice.Name} · {detail}" : choice.Name;

    private bool FirstIsParty => _type is TransactionType.PaymentIn or TransactionType.PaymentOut;

    private PartyType NewPartyType => _type == TransactionType.PaymentOut ? PartyType.Supplier : PartyType.Customer;

    private async Task<IEnumerable<Choice>> SearchFirst(string? text, CancellationToken cancellationToken)
    {
        List<Choice> found = [.. await Search(FirstChoices, text)];
        NoteSearch(text, found.Count > 0);
        return found;
    }

    private async Task AddPartyAsync()
    {
        if (await AddUnknownPartyAsync(NewPartyType) is not { } party) return;
        _parties = [.. _parties, party];
        _first = FirstChoices.FirstOrDefault(c => c.Id == party.Id);
        Errors.Remove(FirstKey);
    }

    private Task<IEnumerable<Choice>> SearchSecond(string? text, CancellationToken cancellationToken) => Search(SecondChoices, text);

    private static Task<IEnumerable<Choice>> Search(IEnumerable<Choice> choices, string? text) =>
        Task.FromResult(string.IsNullOrWhiteSpace(text)
            ? choices
            : choices.Where(c => c.Name.Contains(text.Trim(), StringComparison.CurrentCultureIgnoreCase)));

    protected override async Task ReadFormAsync(Selection page)
    {
        _existing = null;
        _parties = [];
        _accounts = [];
        _categories = [];
        _uploading = false;

        if (Session.Can(Permission.CustomersView) || Session.Can(Permission.SuppliersView))
        {
            var parties = await Data.GetPartiesAsync(page.CompanyId);
            if (!Loaded(page, parties))
            {
                return;
            }

            _parties = parties.Value!;
        }

        if (Session.Can(Permission.AccountsView))
        {
            var accounts = await Data.GetMoneyAccountsAsync(page.CompanyId);
            if (!Loaded(page, accounts))
            {
                return;
            }

            _accounts = accounts.Value!;
        }

        if (Session.Can(Permission.IncomeExpenseView))
        {
            var categories = await Data.GetCategoriesAsync(page.CompanyId);
            if (!Loaded(page, categories))
            {
                return;
            }

            _categories = categories.Value!.Where(c => !c.BuiltIn).ToList();
        }

        if (page.Id is { } id)
        {
            var transaction = await Data.GetTransactionAsync(page.CompanyId, id);
            if (!Loaded(page, transaction))
            {
                return;
            }

            if (transaction.Value!.InvoiceId is { } document)
            {
                Navigation.NavigateTo(InvoiceLabels.Href(document), replace: true); // changed only through its document
                return;
            }

            Show(transaction.Value!);
        }
        else
        {
            var wanted = MasterValidation.ParseTransactionType(TypeQuery);
            var offered = OfferedTypes;
            _type = wanted is { } w && offered.Contains(w) ? w : offered.FirstOrDefault();
            ResetEntryFields();
            _date = DateTime.Today;
            _second = DefaultSecond();
        }
    }

    private void Show(TransactionDto existing)
    {
        _existing = existing;
        _type = MasterValidation.ParseTransactionType(existing.Type)!.Value;
        _amount = existing.Amount;
        _date = existing.Date.ToDateTime(TimeOnly.MinValue);
        _remarks = existing.Remarks;
        _chequeNo = existing.ChequeNo;
        _chequeDate = existing.ChequeDate?.ToDateTime(TimeOnly.MinValue);
        if (!FormTypes.Contains(_type))
        {
            return;
        }

        var (firstId, secondId) = MoneyIsFrom
            ? (existing.ToAccountId, existing.FromAccountId)
            : (existing.FromAccountId, existing.ToAccountId);
        _first = FirstChoices.FirstOrDefault(c => c.Id == firstId);
        _second = SecondChoices.FirstOrDefault(c => c.Id == secondId);
    }

    /// <summary>The first money account (Cash) for a payment method; a transfer's destination is left to choose.</summary>
    private Choice? DefaultSecond() => _type == TransactionType.TransferMoney ? null : SecondChoices.FirstOrDefault();

    private void ChangeType(TransactionType type)
    {
        var method = _type == TransactionType.TransferMoney ? null : _second;
        _type = type;
        _first = null;
        _second = type == TransactionType.TransferMoney ? null : method ?? DefaultSecond();
        Errors = [];
    }

    private void ResetEntryFields() =>
        (_first, _amount, _remarks, _chequeNo, _chequeDate) = (null, null, null, null, null);

    private CreateTransactionRequest? ValidatedDraft()
    {
        SaveError = null;
        var first = _first?.Id ?? Guid.Empty;
        var second = _second?.Id ?? Guid.Empty;
        var (from, to) = MoneyIsFrom ? (second, first) : (first, second);
        var date = _date is { } d ? DateOnly.FromDateTime(d) : (DateOnly?)null;
        var chequeDate = ShowCheque && _chequeDate is { } cd ? DateOnly.FromDateTime(cd) : (DateOnly?)null;
        var chequeNo = ShowCheque ? _chequeNo : null;

        // A new entry left on this device's today sends no date, so the server uses the company's today (D12).
        var create = new CreateTransactionRequest(
            _type.ToString(), IsNew && (DateLocked || _date == DateTime.Today) ? null : date,
            _amount ?? 0, from, to, _remarks, chequeNo, chequeDate, DraftId, CheckForDuplicates: _first?.IsParty == true);
        Errors = MasterValidation.Validate(create, Loc.ForValidation());
        if (!IsNew && date is null)
        {
            Errors["date"] = [Loc["Transactions.Form.DateRequired"]];
        }

        // An unreadable miti must not fall back to the date the field held before.
        if (_dateField?.IsInvalid == true)
        {
            Errors["date"] = [Loc["Calendar.InvalidBs"]];
        }

        if (ShowCheque && _chequeDateField?.IsInvalid == true)
        {
            Errors["chequeDate"] = [Loc["Calendar.InvalidBs"]];
        }

        if (Errors.Count == 0) return create;
        Form?.FocusFirstErrorAfterRender();
        return null;
    }

    private Task<ApiResult<TransactionDto>> SubmitAsync(Selection page, CreateTransactionRequest draft)
    {
        if (page.Id is not { } id) return Data.AddTransactionAsync(page.CompanyId, draft);

        var update = new UpdateTransactionRequest(draft.Date!.Value, draft.Amount, draft.FromAccountId, draft.ToAccountId,
            draft.Remarks, draft.ChequeNo, draft.ChequeDate, CheckForDuplicates: draft.CheckForDuplicates);
        return Data.UpdateTransactionAsync(page.CompanyId, id, update);
    }

    private async Task SaveAsync(bool andNew)
    {
        if (!IsLoaded || Current is not { Busy: false } page || _uploading || ValidatedDraft() is not { } draft)
        {
            return;
        }

        page.Busy = true;
        try
        {
            var partyName = _first is { IsParty: true } party ? party.Name : null;
            var files = _files;
            var result = await SubmitAsync(page, draft);
            if (result.DuplicateWarning is { } warning && partyName is not null)
            {
                if (Current != page || !await ConfirmDuplicateAsync(warning, partyName) || Current != page)
                {
                    return;
                }

                // Keep the ledger day the user just confirmed, even if the company crossed midnight.
                result = await SubmitAsync(page, draft with
                {
                    Date = page.Id is null ? warning.Matches[0].Date : draft.Date,
                    CheckForDuplicates = false,
                });
            }

            if (Current != page) return;
            if (!result.Ok)
            {
                SaveError = result.Error;
                return;
            }

            Snackbar.Add(Loc["Transactions.Form.SavedSnackbar", Label(_type), Money.Format(result.Value!.Amount)], Severity.Success);
            if (page.Id is null && files is not null)
            {
                // The entry is saved; the files go to it before this page navigates away or resets.
                await files.UploadStagedAsync(result.Value!.Id);
                if (Current != page) return;
            }

            if (!andNew)
            {
                Navigation.NavigateTo("transactions", new NavigationOptions
                {
                    HistoryEntryState = SavedEntryNotice.For(result.Value!.Id, DateTimeOffset.UtcNow),
                });
                return;
            }

            // Save & New keeps the type, date and payment method (plan § 8.4); balances are reloaded.
            BeginDraft();
            ResetEntryFields();
            await ReloadBalancesAsync(page);
            if (Current == page) Form?.FocusFirstAfterRender();
        }
        finally
        {
            page.Busy = false;
        }
    }

    private async Task<bool> ConfirmDuplicateAsync(DuplicateTransactionWarning warning, string partyName)
    {
        var accountNames = _accounts.ToDictionary(a => a.Id, a => a.Name);
        var parameters = new DialogParameters<DuplicateTransactionDialog>
        {
            { x => x.Warning, warning },
            { x => x.PartyName, partyName },
            { x => x.AccountNames, accountNames },
        };
        var dialog = await Dialogs.ShowAsync<DuplicateTransactionDialog>(Loc["Transactions.Duplicate.Title"], parameters,
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseOnEscapeKey = true });
        return await dialog.Result is { Canceled: false, Data: true };
    }

    private async Task ReloadBalancesAsync(Selection page)
    {
        if (Session.Can(Permission.CustomersView) || Session.Can(Permission.SuppliersView))
        {
            var parties = await Data.GetPartiesAsync(page.CompanyId);
            if (Current != page) return;
            _parties = parties.Value ?? _parties;
        }

        if (Session.Can(Permission.AccountsView))
        {
            var accounts = await Data.GetMoneyAccountsAsync(page.CompanyId);
            if (Current != page) return;
            _accounts = accounts.Value ?? _accounts;
            _second = _second is null ? null : SecondChoices.FirstOrDefault(c => c.Id == _second.Id);
        }
    }

    private Task VoidAsync() => ConfirmDeleteAsync(Data.DeleteTransactionAsync, "transactions",
        Loc["Transactions.Form.VoidTitle"], Loc["Transactions.Form.VoidMessage"], Loc["Transactions.Form.VoidEntry"],
        Loc["Transactions.Form.VoidedSnackbar"], Loc["Transactions.Form.GenericError"]);

    private sealed record Choice(Guid Id, string Name, decimal? Balance = null, bool IsParty = false);
}
