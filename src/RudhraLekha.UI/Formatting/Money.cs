using System.Globalization;

namespace RudhraLekha.UI.Formatting;

/// <summary>
/// Amounts as Nepali users read them (D2): "Rs." and lakh grouping, e.g. Rs. 12,34,567.50.
/// Uses its own number format, so it doesn't depend on the device's culture data.
/// </summary>
public static class Money
{
    private static readonly NumberFormatInfo Lakh = new()
    {
        NumberGroupSizes = [3, 2],
        NumberGroupSeparator = ",",
        NumberDecimalSeparator = ".",
        NumberDecimalDigits = 2,
        NegativeSign = "-",
    };

    /// <summary>"Rs. 1,23,456.00"; negative amounts as "-Rs. 1,23,456.00".</summary>
    public static string Format(decimal amount)
    {
        var text = (amount < 0 ? "-Rs. " : "Rs. ") + Number(Math.Abs(amount));
        // In right-to-left text, isolate it so the sign, "Rs." and the digits keep their order.
        return CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft ? "\u2066" + text + "\u2069" : text;
    }

    /// <summary><see cref="Format"/> in three pieces, "Rs. ", "1,23,456" and ".00", for figures that set them apart.</summary>
    public static (string Unit, string Rupees, string Paisa) Parts(decimal amount)
    {
        var text = Format(amount);
        var rupees = text.AsSpan().IndexOfAnyInRange('0', '9');
        var paisa = text.LastIndexOf(Lakh.NumberDecimalSeparator, StringComparison.Ordinal);
        return (text[..rupees], text[rupees..paisa], text[paisa..]);
    }

    /// <summary>"1,23,456.00" without the currency.</summary>
    public static string Number(decimal amount) => amount.ToString("N2", Lakh);
}
