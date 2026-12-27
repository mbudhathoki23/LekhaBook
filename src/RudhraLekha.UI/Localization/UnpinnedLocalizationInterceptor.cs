using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;

namespace RudhraLekha.UI.Localization;

/// <summary>
/// Keeps MudBlazor from pinning the language. While it reads one of its own English texts it assigns
/// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/> and then assigns the old value back. In the apps
/// that leaves the language of that moment fixed on the UI thread, and a later <see cref="Languages.Apply"/>, which
/// changes the default, does nothing until a restart (seen with MudBlazor 9.15).
/// .NET undoes culture changes made inside an execution context when it ends, so each lookup gets its own.
/// </summary>
public sealed class UnpinnedLocalizationInterceptor(ILoggerFactory loggerFactory, MudLocalizer? mudLocalizer = null)
    : DefaultLocalizationInterceptor(loggerFactory, mudLocalizer)
{
    public override LocalizedString Handle(string key, params object[] arguments)
    {
        // Null only where the caller suppressed the flow of the context: there is nothing to run the lookup in.
        if (ExecutionContext.Capture() is not { } context) return base.Handle(key, arguments);

        LocalizedString? text = null;
        ExecutionContext.Run(context, _ => text = base.Handle(key, arguments), null);
        return text!;
    }
}
