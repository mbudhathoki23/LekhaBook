using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Components;

/// <summary>Party and money account statements display the account and its ledger together.</summary>
public abstract class LedgerPage<T> : BookPage where T : class
{
    protected T? Account { get; private set; }
    protected LedgerDto? Ledger { get; private set; }

    protected async Task ReadLedgerAsync(Selection page, Func<Guid, Guid, Task<ApiResult<T>>> getAccount,
        Func<Guid, Guid, Task<ApiResult<LedgerDto>>> getLedger)
    {
        (Account, Ledger) = (null, null);
        if (page.Id is not { } id) return;

        var account = await getAccount(page.CompanyId, id);
        if (!Loaded(page, account)) return;

        var ledger = await getLedger(page.CompanyId, id);
        if (Loaded(page, ledger)) (Account, Ledger) = (account.Value, ledger.Value);
    }

    protected async Task AdjustBalanceAsync(string name, decimal balance, bool isParty)
    {
        if (!IsLoaded || Current is not { Busy: false, Id: { } id } page) return;

        page.Busy = true;
        try
        {
            var parameters = new DialogParameters<AdjustBalanceDialog>
            {
                { x => x.CompanyId, page.CompanyId },
                { x => x.AccountId, id },
                { x => x.Name, name },
                { x => x.IsParty, isParty },
                { x => x.Balance, balance },
                { x => x.IsCurrent, () => Current == page },
            };
            var title = Strings[isParty ? "Adjust.PartyButton" : "Adjust.AccountButton"];
            var dialog = await Dialogs.ShowAsync<AdjustBalanceDialog>(title, parameters,
                new DialogOptions { MaxWidth = MaxWidth.ExtraSmall, FullWidth = true });
            if (await dialog.Result is { Canceled: false } && Current == page)
            {
                await LoadAsync();
            }
        }
        finally
        {
            page.Busy = false;
        }
    }
}
