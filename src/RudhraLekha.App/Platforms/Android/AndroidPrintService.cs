using Android.Content;
using Android.Print;
using RudhraLekha.UI.Services;

namespace RudhraLekha.App.Services;

/// <summary>Android's web view has no window.print, so the page goes to the system print dialog, which also saves PDFs.</summary>
internal sealed class AndroidPrintService : IPrintService
{
    public Task PrintAsync(string title, bool landscape = false) => MainThread.InvokeOnMainThreadAsync(() =>
    {
        var page = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page as MainPage;
        if (page?.WebView is not { } webView || Platform.CurrentActivity?.GetSystemService(Context.PrintService) is not PrintManager printer)
        {
            return;
        }

        var a4 = PrintAttributes.MediaSize.IsoA4!;
        // Margins come from the page's own print styles.
        using var paper = new PrintAttributes.Builder()
            .SetMediaSize(landscape ? a4.AsLandscape()! : a4)!
            .SetMinMargins(PrintAttributes.Margins.NoMargins!)!
            .Build();
        printer.Print(title, webView.CreatePrintDocumentAdapter(title), paper);
    });
}
