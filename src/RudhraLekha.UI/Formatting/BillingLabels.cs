using System.Globalization;

namespace RudhraLekha.UI.Formatting;

/// <summary>
/// Resource keys and RTL-safe currency formatting for Plan &amp; Billing screens across all 6 languages.
/// </summary>
public static class BillingLabels
{
    public static string PlanKey(string? planCode) => planCode switch
    {
        "Trial" => "Billing.Plan.Trial",
        "ProMonthly" => "Billing.Plan.ProMonthly",
        "ProYearly" => "Billing.Plan.ProYearly",
        "BusinessMonthly" => "Billing.Plan.BusinessMonthly",
        "BusinessYearly" => "Billing.Plan.BusinessYearly",
        _ => planCode ?? string.Empty,
    };

    /// <summary>Short plan family name for pricing cards (e.g. "Pro Cloud" / "Business Team").</summary>
    public static string PlanFamilyKey(string? planCode) => planCode switch
    {
        "Trial" => "Billing.Plan.Trial",
        "ProMonthly" or "ProYearly" => "Billing.Plan.Pro",
        "BusinessMonthly" or "BusinessYearly" => "Billing.Plan.Business",
        _ => planCode ?? string.Empty,
    };

    public static string SubscriptionStatusKey(string? status) => status switch
    {
        "Trialing" => "Billing.Status.Trialing",
        "Active" => "Billing.Status.Active",
        "Expired" => "Billing.Status.Expired",
        "Cancelled" => "Billing.Status.Cancelled",
        _ => status ?? string.Empty,
    };

    public static string PaymentStatusKey(string? status) => status switch
    {
        "Pending" => "Billing.PaymentStatus.Pending",
        "Completed" => "Billing.PaymentStatus.Completed",
        "Failed" => "Billing.PaymentStatus.Failed",
        "Refunded" => "Billing.PaymentStatus.Refunded",
        _ => status ?? string.Empty,
    };

    public static string ProviderKey(string? provider) => provider switch
    {
        "ESewa" => "Billing.Provider.ESewa",
        "Khalti" => "Billing.Provider.Khalti",
        "Stripe" => "Billing.Provider.Stripe",
        "GooglePlay" => "Billing.Provider.GooglePlay",
        "Manual" => "Billing.Provider.Manual",
        _ => provider ?? string.Empty,
    };

    /// <summary>Formats a plan card price with lakh grouping for NPR and Unicode LTR isolation for Arabic RTL.</summary>
    public static string FormatPlanPrice(decimal amount, string currency)
    {
        string text;
        if (string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase))
        {
            text = "$" + amount.ToString("0.##", CultureInfo.InvariantCulture);
        }
        else
        {
            var number = Money.Number(Math.Abs(amount));
            if (amount == Math.Truncate(amount) && number.EndsWith(".00", StringComparison.Ordinal))
            {
                number = number[..^3];
            }
            text = (amount < 0 ? "-Rs. " : "Rs. ") + number;
        }

        return IsolateIfRtl(text);
    }

    /// <summary>Formats a recorded payment amount with 2 decimals and RTL isolation.</summary>
    public static string FormatPaymentAmount(decimal amount, string currency)
    {
        var text = string.Equals(currency, "NPR", StringComparison.OrdinalIgnoreCase)
            ? (amount < 0 ? "-Rs. " : "Rs. ") + Money.Number(Math.Abs(amount))
            : $"{currency} {amount.ToString("0.00", CultureInfo.InvariantCulture)}";

        return IsolateIfRtl(text);
    }

    private static string IsolateIfRtl(string text) =>
        CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft ? "\u2066" + text + "\u2069" : text;
}
