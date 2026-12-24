namespace RudhraLekha.App;

public partial class MainPage : ContentPage
{
	public MainPage()
	{
		InitializeComponent();
#if !DEBUG
		blazorWebView.BlazorWebViewInitialized += OnBlazorWebViewInitialized;
#endif
	}

#if !DEBUG
	private static void OnBlazorWebViewInitialized(
		object? sender,
		Microsoft.AspNetCore.Components.WebView.BlazorWebViewInitializedEventArgs e)
	{
#if WINDOWS
		var settings = e.WebView.CoreWebView2.Settings;
		settings.AreDevToolsEnabled = false;
		settings.AreDefaultContextMenusEnabled = false;
		settings.AreBrowserAcceleratorKeysEnabled = false;
#endif
	}
#endif

#if IOS
	/// <summary>The native view that shows the screens, for printing them.</summary>
	internal WebKit.WKWebView? WebView => blazorWebView.Handler?.PlatformView as WebKit.WKWebView;
#endif

#if ANDROID
	/// <summary>The native view that shows the screens, for printing them.</summary>
	internal Android.Webkit.WebView? WebView => blazorWebView.Handler?.PlatformView as Android.Webkit.WebView;

	/// <summary>
	/// Android Back. The answer from the screens comes later, so every press is taken here and the app is
	/// left only when the screens say there is nowhere to go (see BackNavigator).
	/// </summary>
	protected override bool OnBackButtonPressed()
	{
		_ = HandleBackAsync();
		return true;
	}

	private async Task HandleBackAsync()
	{
		var dispatched = await blazorWebView.TryDispatchAsync(services =>
			_ = services.GetRequiredService<RudhraLekha.UI.Services.BackNavigator>()
				.HandleAsync(() => MainThread.BeginInvokeOnMainThread(LeaveApp)));
		if (!dispatched)
		{
			LeaveApp(); // the screens have not started yet
		}
	}

	// Like Home: the app stays as it was and comes back to the same screen.
	private static void LeaveApp() => Platform.CurrentActivity?.MoveTaskToBack(true);
#endif
}
