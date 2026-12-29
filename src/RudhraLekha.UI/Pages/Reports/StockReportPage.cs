using System.Globalization;
using Microsoft.AspNetCore.Components;
using RudhraLekha.Application;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Pages.Reports;

/// <summary>The stock reports are worked out where the books are, so another period is asked for again.</summary>
public abstract class StockReportPage : ReportPage
{
    [Inject] protected IStockService Stock { get; set; } = null!;

    private int _request;

    protected override PeriodPreset InitialPreset => PeriodPreset.ThisFiscalYear;

    /// <summary>Reads the figures for what is chosen now. <paramref name="isLatest"/> is false once something else was chosen.</summary>
    protected abstract Task ReadFiguresAsync(Selection page, Func<bool> isLatest);

    protected Task ReadFiguresAsync(Selection page)
    {
        var number = ++_request;
        ForgetFailure();
        return ReadFiguresAsync(page, () => number == _request && Current == page);
    }

    protected Task ChangePeriodAsync((PeriodPreset Preset, ReportRange Range) period)
    {
        SetPeriod(period);
        return ReadAgainAsync();
    }

    /// <summary>After another choice. A page that never loaded starts over, since more than the figures is missing.</summary>
    protected Task ReadAgainAsync() =>
        Current is not { } page || !CanRead ? Task.CompletedTask : IsLoaded ? ReadFiguresAsync(page) : LoadAsync();

    /// <summary>"12.5 kg", kept in that order inside right-to-left text, as <see cref="Money.Format"/> does.</summary>
    protected static string Amount(decimal quantity, string? unit)
    {
        var text = string.IsNullOrWhiteSpace(unit) ? InvoiceLabels.Quantity(quantity) : $"{InvoiceLabels.Quantity(quantity)} {unit}";
        return CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft ? "\u2066" + text + "\u2069" : text;
    }

    protected static string CsvQuantity(decimal quantity) => quantity.ToString("0.###", CultureInfo.InvariantCulture);
}
