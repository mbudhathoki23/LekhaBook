using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MudBlazor;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Components;

/// <summary>
/// Blazor can reuse the same page for another record while a request or dialog is still open.
/// Each load owns its busy state and only the current load can display results or authorize a write.
/// </summary>
public abstract class BookPage : ComponentBase, IDisposable
{
    [Inject] protected ISessionService Session { get; set; } = null!;
    [Inject] protected IDataService Data { get; set; } = null!;
    [Inject] protected NavigationManager Navigation { get; set; } = null!;
    [Inject] protected ISnackbar Snackbar { get; set; } = null!;
    [Inject] protected IDialogService Dialogs { get; set; } = null!;
    [Inject] protected IStringLocalizer<SharedResource> Strings { get; set; } = null!;

    protected sealed class Selection(Guid companyId, Guid? userId, Guid? id)
    {
        public Guid CompanyId { get; } = companyId;
        public Guid? UserId { get; } = userId;
        public Guid? Id { get; } = id;
        public bool Busy { get; set; }
    }

    private Selection? _selection;
    protected abstract Guid? RecordId { get; }
    protected abstract Task ReadAsync(Selection page);

    protected Selection? Current => _selection is { } page && page.Id == RecordId
        && page.CompanyId == Session.CurrentCompany?.CompanyId && page.UserId == Session.Me?.UserId
        && Session.IsSignedIn && !Session.IsLocked ? page : null;

    protected bool Busy => Current?.Busy == true;
    protected string? LoadFailure { get; private set; }
    protected bool Offline { get; private set; }
    protected bool IsLoaded { get; private set; }

    protected override Task OnParametersSetAsync() => LoadAsync();

    /// <summary>The cascading value in which the router passes on the address being shown (see Routes.razor).</summary>
    public const string AddressParameter = "PageAddress";

    /// <summary>The path inside the app, without its query: "purchases" or "reports/cash".</summary>
    public static string AddressOf(NavigationManager navigation) =>
        navigation.ToBaseRelativePath(navigation.Uri).Split('?', '#')[0].TrimEnd('/');

    /// <summary>
    /// Whether <paramref name="address"/>, from the router, is not one of this page's own fixed addresses. The router
    /// announces the next page's address just before it removes this one, which must not load once more for it.
    /// </summary>
    protected bool IsLeaving(string? address) => address is not null
        && !GetType().GetCustomAttributes<RouteAttribute>().Any(r => string.Equals(r.Template.Trim('/'), address, StringComparison.OrdinalIgnoreCase));

    protected async Task LoadAsync()
    {
        IsLoaded = false;
        LoadFailure = null;
        _selection = null;
        if (Session.CurrentCompany is not { } company) return;

        var page = _selection = new Selection(company.CompanyId, Session.Me?.UserId, RecordId);
        await ReadAsync(page);
        if (Current == page && LoadFailure is null) IsLoaded = true;
    }

    /// <summary>Before asking again for a part of a loaded page, so that an earlier failure doesn't hide the answer.</summary>
    protected void ForgetFailure() => (LoadFailure, Offline) = (null, false);

    protected bool Loaded<T>(Selection page, ApiResult<T> result)
    {
        if (page != Current) return false;
        if (result.Ok) return true;
        (LoadFailure, Offline) = (result.Error, result.IsNetworkError);
        return false;
    }

    protected async Task ConfirmDeleteAsync(Func<Guid, Guid, Task<ApiResult<bool>>> delete, string returnPath,
        string title, string message, string confirm, string success, string fallbackError)
    {
        if (!IsLoaded || Current is not { Busy: false, Id: { } id } page) return;

        page.Busy = true;
        try
        {
            var confirmed = await Dialogs.ShowMessageBoxAsync(title, message,
                yesText: confirm, cancelText: Strings["Common.Cancel"]);
            if (confirmed != true || Current != page) return;

            var result = await delete(page.CompanyId, id);
            if (Current != page) return;
            if (!result.Ok)
            {
                Snackbar.Add(result.Error ?? fallbackError, Severity.Error);
                return;
            }

            Snackbar.Add(success, Severity.Success);
            Navigation.NavigateTo(returnPath);
        }
        finally
        {
            page.Busy = false;
        }
    }

    public void Dispose()
    {
        _selection = null;
        GC.SuppressFinalize(this);
    }
}
