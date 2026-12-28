using Microsoft.AspNetCore.Components;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Components;

/// <summary>Reports share a company calendar and can serve several routes on the same component instance.</summary>
public abstract class ReportPage : BookPage
{
    [Inject] private ICompanyApi Companies { get; set; } = null!;

    private string? _loadedPath;
    protected string Path => AddressOf(Navigation);
    protected sealed override Guid? RecordId => null;
    protected abstract bool CanRead { get; }
    protected virtual PeriodPreset InitialPreset => PeriodPreset.ThisMonth;
    protected CompanyPeriods? Periods { get; private set; }
    protected PeriodPreset Preset { get; private set; }
    protected ReportRange Period { get; private set; }
    protected bool Ready => IsLoaded && Periods is not null && Current is not null && CanRead && LoadFailure is null;

    /// <summary>From the router. Without it Blazor sees no change between two addresses of one page and keeps the old one.</summary>
    [CascadingParameter(Name = AddressParameter)]
    public string? PageAddress { get; set; }

    protected override Task OnParametersSetAsync() =>
        IsLeaving(PageAddress) || (Current is not null && Path == _loadedPath && CanRead) ? Task.CompletedTask : LoadAsync();

    protected sealed override async Task ReadAsync(Selection page)
    {
        Periods = null;
        _loadedPath = null;
        if (!CanRead) return;

        _loadedPath = Path;
        var periods = await CompanyPeriods.LoadAsync(Companies, page.CompanyId);
        if (Current != page || !CanRead) return;

        Periods = periods;
        SetPreset(InitialPreset);
        await ReadReportAsync(page);
    }

    protected abstract Task ReadReportAsync(Selection page);

    protected void SetPreset(PeriodPreset preset)
    {
        if (Periods is not { } periods) return;
        Preset = preset;
        Period = ReportPeriods.For(preset, periods.Today, Session.Calendar(), periods.FiscalYearStartMonth);
    }

    protected virtual void SetPeriod((PeriodPreset Preset, ReportRange Range) period) =>
        (Preset, Period) = period;
}

/// <summary>Both the category menus and the income and expense report use the same posted entries and heads.</summary>
public abstract class CategoryReportPage : ReportPage
{
    protected List<TransactionDto> Entries { get; private set; } = [];
    protected List<CategoryDto> Categories { get; private set; } = [];

    protected sealed override async Task ReadReportAsync(Selection page)
    {
        var entries = await Data.GetTransactionsAsync(page.CompanyId);
        if (!Loaded(page, entries)) return;
        var categories = await Data.GetCategoriesAsync(page.CompanyId);
        if (!Loaded(page, categories)) return;

        (Entries, Categories) = (entries.Value!, categories.Value!);
    }

    protected async Task RefreshCategoriesAsync(Selection page)
    {
        var categories = await Data.GetCategoriesAsync(page.CompanyId);
        if (Loaded(page, categories)) Categories = categories.Value!;
    }
}
