using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using RudhraLekha.UI.Localization;

namespace RudhraLekha.UI.Help;

/// <summary>One screen explained: what it is for, the steps to fill it in, and what to watch for.</summary>
public sealed record HelpTopic(string Id, string Title, string Intro, IReadOnlyList<string> Steps, IReadOnlyList<string> Tips);

/// <summary>
/// The help of the forms and the user manual are the same texts, in <c>help.{language}.json</c>, inside the app so
/// that they also open offline. <c>{{Key}}</c> stands for the name on the screen, so the two can't drift apart.
/// </summary>
public static partial class HelpTexts
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<HelpTopic>> Loaded = new();

    /// <summary>All topics in the current language, in the order of the manual. The view fills in the names of the texts.</summary>
    public static IReadOnlyList<HelpTopic> All(IStringLocalizer<SharedResource> loc) =>
        [.. Raw(Languages.Normalize(CultureInfo.CurrentUICulture.Name)).Select(t => t with { Title = Fill(t.Title, loc) })];

    public static HelpTopic? Find(string id, IStringLocalizer<SharedResource> loc) => All(loc).FirstOrDefault(t => t.Id == id);

    /// <summary>The picture of the screen. Pictures exist in English and Nepali; other languages show the English one.</summary>
    public static string Picture(string id)
    {
        var language = Languages.Normalize(CultureInfo.CurrentUICulture.Name) == Languages.Nepali ? Languages.Nepali : Languages.English;
        return $"_content/RudhraLekha.UI/help/{language}/{id}.webp";
    }

    /// <summary>The texts of one language as written, with the names still as keys.</summary>
    public static IReadOnlyList<HelpTopic> Raw(string language) => Loaded.GetOrAdd(language, static code =>
    {
        using var file = typeof(HelpTexts).Assembly.GetManifestResourceStream($"help.{code}.json")
            ?? throw new InvalidOperationException($"The help in '{code}' is missing.");
        return JsonSerializer.Deserialize<List<HelpTopic>>(file, JsonSerializerOptions.Web)!;
    });

    /// <summary>A text in pieces, so that the names on the screen can stand out from the sentence around them.</summary>
    public static IEnumerable<(string Text, bool IsName)> Pieces(string text, IStringLocalizer<SharedResource> loc)
    {
        var from = 0;
        foreach (Match match in ScreenName().Matches(text))
        {
            if (match.Index > from) yield return (text[from..match.Index], false);
            var key = match.Groups[1].Value;
            yield return (Name(key, loc), !key.EndsWith(".Description", StringComparison.Ordinal));
            from = match.Index + match.Length;
        }

        if (from < text.Length) yield return (text[from..], false);
    }

    private static string Fill(string text, IStringLocalizer<SharedResource> loc) =>
        ScreenName().Replace(text, m => Name(m.Groups[1].Value, loc));

    // Required fields are marked with * on the form; a sentence reads better without it.
    private static string Name(string key, IStringLocalizer<SharedResource> loc) => loc[key].Value.TrimEnd(' ', '*');

    [GeneratedRegex(@"\{\{([^}]+)\}\}")]
    public static partial Regex ScreenName();
}
