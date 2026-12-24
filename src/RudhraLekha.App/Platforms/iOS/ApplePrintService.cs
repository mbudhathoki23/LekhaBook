using RudhraLekha.UI.Services;
using UIKit;

namespace RudhraLekha.App.Services;

/// <summary>The iOS web view ignores window.print, so the page goes to the system print sheet, which also saves PDFs.</summary>
internal sealed class ApplePrintService : IPrintService
{
    public Task PrintAsync(string title, bool landscape = false) => MainThread.InvokeOnMainThreadAsync(() =>
    {
        var page = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page as MainPage;
        if (page?.WebView is not { } webView || !UIPrintInteractionController.PrintingAvailable)
        {
            return;
        }

        var info = UIPrintInfo.PrintInfo;
        info.JobName = title;
        info.OutputType = UIPrintInfoOutputType.General;
        info.Orientation = landscape ? UIPrintInfoOrientation.Landscape : UIPrintInfoOrientation.Portrait;

        var printer = UIPrintInteractionController.SharedPrintController;
        printer.PrintInfo = info;
        printer.PrintFormatter = webView.ViewPrintFormatter;
        // An iPad shows the sheet as a popover, which needs a place to point at.
        if (UIDevice.CurrentDevice.UserInterfaceIdiom == UIUserInterfaceIdiom.Pad)
        {
            printer.PresentFromRectInView(new CoreGraphics.CGRect(webView.Bounds.Width / 2, webView.Bounds.Height / 2, 1, 1), webView, true, null);
        }
        else
        {
            printer.Present(true, null);
        }
    });
}
