using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using RudhraLekha.UI.Localization;

namespace RudhraLekha.UI.Tests;

/// <summary>These change the language of the whole process, so nothing else may run beside them.</summary>
[CollectionDefinition(nameof(LanguageChangeTests), DisableParallelization = true)]
public sealed class LanguageChangeCollection;

/// <summary>Changing the language in the apps, where it is the default for every thread and no page reloads.</summary>
[Collection(nameof(LanguageChangeTests))]
public sealed class LanguageChangeTests
{
    /// <summary>MudBlazor assigns the current culture while it reads its own texts, which used to pin the old language.</summary>
    [Theory]
    [InlineData("MudChip_Close")]
    [InlineData("a text MudBlazor does not have")]
    [InlineData("MudChip_Close", "with", "arguments")]
    public void A_new_language_applies_after_MudBlazor_has_read_its_own_texts(string key, params string[] arguments) => OnUiThread(() =>
    {
        using var services = new ServiceCollection().AddLogging().AddRudhraLekhaUI().BuildServiceProvider();
        var texts = services.GetRequiredService<ILocalizationInterceptor>();
        Languages.Apply(Languages.English);
        texts.Handle(key, [.. arguments]);

        Languages.Apply(Languages.Arabic);

        Assert.Equal(Languages.Arabic, Languages.Normalize(CultureInfo.CurrentUICulture.Name));
        Assert.Equal(Languages.Arabic, Languages.Normalize(CultureInfo.CurrentCulture.Name));
    });

    [Fact]
    public void MudBlazor_texts_follow_the_language() => OnUiThread(() =>
    {
        using var services = new ServiceCollection().AddLogging().AddRudhraLekhaUI().BuildServiceProvider();
        var texts = services.GetRequiredService<ILocalizationInterceptor>();
        string Read(string language)
        {
            Languages.Apply(language);
            return texts.Handle(TranslatedKey).Value;
        }

        var english = Read(Languages.English);
        Assert.NotEqual(english, Read(Languages.Arabic));
        Assert.Equal(english, Read(Languages.English));
    });

    private const string TranslatedKey = "MudChip_Close";

    /// <summary>A thread that, like the apps' UI thread, starts without a culture of its own.</summary>
    private static void OnUiThread(Action test)
    {
        var (culture, uiCulture) = (CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture);
        Exception? failure = null;
        try
        {
            using var flow = ExecutionContext.SuppressFlow();
            var thread = new Thread(() => failure = Record.Exception(test));
            thread.Start();
            thread.Join();
        }
        finally
        {
            (CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture) = (culture, uiCulture);
        }

        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }
}
