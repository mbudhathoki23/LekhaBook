using System.Xml.Linq;

namespace RudhraLekha.Web.Services;

internal sealed record PublicPageDetails(string Title, string Description);

internal static class PublicSite
{
    public const string Origin = "https://lekhabooknepal.com";
    public const string Brand = "Rudhra Lekha";

    private static readonly IReadOnlyDictionary<string, PublicPageDetails> Pages =
        new Dictionary<string, PublicPageDetails>(StringComparer.OrdinalIgnoreCase)
        {
            ["/"] = new(Brand, "Keep party ledgers, record payments and expenses, and work with Nepali BS and Gregorian dates. Use the web app or work offline on Android."),
            ["/pricing"] = new("Pricing", "Compare free offline bookkeeping and the web features available with a cloud account."),
            ["/download"] = new("Download for Android", "Install the Rudhra Lekha Android app for offline bookkeeping and optional cloud sync."),
            ["/about"] = new("About", "Learn how Rudhra Lekha helps small businesses in Nepal manage their books."),
            ["/contact"] = new("Contact", "Find the support channel for Rudhra Lekha."),
            ["/privacy"] = new("Privacy", "Learn how Rudhra Lekha handles local books, account data, and report links."),
            ["/terms"] = new("Terms of use", "Read the conditions for using Rudhra Lekha and sharing business records."),
            ["/faq"] = new("Frequently asked questions", "Find answers about offline bookkeeping, cloud sync, calendars, and reports."),
            ["/signin"] = new("Sign in", "Sign in to your Rudhra Lekha account and open your cloud books."),
            ["/signup"] = new("Create an account", "Create a Rudhra Lekha account to use your books on the web and sync them across devices."),
        };

    public static string NormalizePath(string? path) => (path ?? "").TrimEnd('/') is { Length: > 0 } value
        ? value.ToLowerInvariant()
        : "/";

    public static PublicPageDetails? ForPath(string path) => Pages.GetValueOrDefault(path);

    public static string Sitemap()
    {
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        return new XElement(ns + "urlset", Pages.Keys.Select(path =>
            new XElement(ns + "url", new XElement(ns + "loc", Origin + path)))).ToString();
    }
}
