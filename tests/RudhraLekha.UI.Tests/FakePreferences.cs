using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

internal sealed class FakePreferences : IThemeService, IPlatformInfo, ILanguageService
{
    public string Platform { get; init; } = "Windows";
    public string FormFactor => "Desktop";
    public string CurrentCode => "en";
    public bool IsDarkMode { get; private set; }
    public event EventHandler? Changed;
    public Task InitializeAsync() => Task.CompletedTask;
    public Task<bool> SetAsync(string code) => Task.FromResult(false);
    public Task SetDarkModeAsync(bool dark)
    {
        IsDarkMode = dark;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}
