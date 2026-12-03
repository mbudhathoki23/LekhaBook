namespace RudhraLekha.App;

// Fully qualified: inside namespace RudhraLekha.App, a bare "Application" would mean the RudhraLekha.Application namespace.
public partial class App : Microsoft.Maui.Controls.Application
{
	public App()
	{
		InitializeComponent();

		// The saved language (English by default) is applied before the first screen is built.
		RudhraLekha.UI.Localization.Languages.Apply(
			Microsoft.Maui.Storage.Preferences.Default.Get<string?>(RudhraLekha.UI.Localization.Languages.PreferenceKey, null));
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new MainPage()) { Title = "Rudhra Lekha" };
	}
}
