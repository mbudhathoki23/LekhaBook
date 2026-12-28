using System.Globalization;
using System.Text.RegularExpressions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MudBlazor;
using RudhraLekha.UI.Help;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Pages;

namespace RudhraLekha.UI.Tests;

public sealed partial class HelpTests : ComponentTestContext
{
    private readonly IStringLocalizer<SharedResource> _loc;

    public HelpTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddRudhraLekhaUI();
        _loc = Services.GetRequiredService<IStringLocalizer<SharedResource>>();
    }

    public static TheoryData<string> Codes => [.. Languages.Supported.Select(l => l.Code)];

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_language_explains_the_same_screens_with_names_that_exist(string code)
    {
        var english = HelpTexts.Raw(Languages.English);
        var topics = HelpTexts.Raw(code);

        Assert.Equal(english.Select(t => (t.Id, t.Steps.Count, t.Tips.Count)), topics.Select(t => (t.Id, t.Steps.Count, t.Tips.Count)));
        foreach (var (topic, source) in topics.Zip(english))
        {
            Assert.All(Texts(topic), text => Assert.False(string.IsNullOrWhiteSpace(text)));
            Assert.Equal(Names(source), Names(topic));
            Assert.All(Names(topic), name => Assert.False(_loc[name].ResourceNotFound, $"{topic.Id}: {name}"));
        }
    }

    [Fact]
    public void Every_topic_has_its_pictures_and_every_button_its_topic()
    {
        var ui = UiFolder();
        var ids = HelpTexts.Raw(Languages.English).Select(t => t.Id).ToHashSet();
        foreach (var (id, language) in ids.SelectMany(id => new[] { (id, "en"), (id, "ne") }))
        {
            Assert.True(File.Exists(Path.Combine(ui, "wwwroot", "help", language, id + ".webp")), $"{language}/{id}.webp");
        }

        var used = Directory.EnumerateFiles(ui, "*.razor", SearchOption.AllDirectories)
            .SelectMany(file => Button().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value)).ToList();
        Assert.True(used.Count >= 14, $"{used.Count} buttons");
        Assert.All(used, topic => Assert.Contains(topic, ids));
    }

    [Fact]
    public async Task The_button_opens_the_help_in_a_dialog_and_leaves_the_form_open()
    {
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        var button = Render<HelpButton>(p => p.Add(b => b.Topic, "party"));

        await button.Find("[data-help=party]").ClickAsync(new());

        dialogs.WaitForAssertion(() => Assert.Contains("Add Party", dialogs.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("{{", dialogs.Markup, StringComparison.Ordinal);
        Assert.NotEmpty(dialogs.FindAll("img[src$='help/en/party.webp']"));
        Assert.Empty(dialogs.FindAll("a[href^='help#']"));
    }

    [Fact]
    public void The_manual_lists_and_explains_every_topic_in_the_chosen_language()
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = Languages.CultureFor(Languages.Nepali);
            var manual = Render<HelpPage>();

            Assert.Equal(HelpTexts.Raw(Languages.Nepali).Select(t => t.Id), manual.FindAll(".help-topic").Select(t => t.Id));
            Assert.Contains("पहिलो पटकको सेटअप", manual.Markup, StringComparison.Ordinal);
            Assert.All(manual.FindAll(".help-picture"), p => Assert.Contains("/ne/", p.GetAttribute("src"), StringComparison.Ordinal));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    private static IEnumerable<string> Texts(HelpTopic t) => [t.Title, t.Intro, .. t.Steps, .. t.Tips];

    private static List<string> Names(HelpTopic t) =>
        [.. Texts(t).SelectMany(x => HelpTexts.ScreenName().Matches(x).Select(m => m.Groups[1].Value)).Distinct().Order(StringComparer.Ordinal)];

    private static string UiFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "RudhraLekha.sln"))) folder = folder.Parent;
        return Path.Combine(folder!.FullName, "src", "RudhraLekha.UI");
    }

    [GeneratedRegex("<HelpButton Topic=\"([a-z]+)\"")]
    private static partial Regex Button();
}
