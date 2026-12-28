namespace RudhraLekha.App;

// Fully qualified: inside namespace RudhraLekha.App, a bare "Application" would mean the RudhraLekha.Application namespace.
public partial class App : Microsoft.Maui.Controls.Application
{
	public App()
	{
		InitializeComponent();

		// MAUI's default moves the window for the keyboard, which does nothing for a web view: the box being
		// typed in stayed behind it. Resizing lets the web view scroll that box into view.
		Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.Application.SetWindowSoftInputModeAdjust(
			this, Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.WindowSoftInputModeAdjust.Resize);

		// The saved language (English by default) is applied before the first screen is built.
		RudhraLekha.UI.Localization.Languages.Apply(
			Microsoft.Maui.Storage.Preferences.Default.Get<string?>(RudhraLekha.UI.Localization.Languages.PreferenceKey, null));
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new MainPage()) { Title = "Rudhra Lekha" };
	}
}
