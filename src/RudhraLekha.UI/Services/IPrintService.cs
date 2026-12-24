using Microsoft.JSInterop;

namespace RudhraLekha.UI.Services;

/// <summary>Prints the page on screen; the print styles leave out everything but the document.</summary>
public interface IPrintService
{
    /// <param name="title">The name of the print job, and of the file when it is saved as a PDF.</param>
    /// <param name="landscape">For wide tables. A browser takes this from the page's own styles instead.</param>
    Task PrintAsync(string title, bool landscape = false);
}

/// <summary>The browser's own print dialog, for the web app and Windows. The Android and iOS web views have none.</summary>
public sealed class BrowserPrintService(IJSRuntime js) : IPrintService
{
    public async Task PrintAsync(string title, bool landscape = false)
    {
        try
        {
            await js.InvokeVoidAsync("window.print");
        }
        catch (Exception ex) when (BrowserInterop.IsUnavailable(ex))
        {
            // The page closed before the browser could open the print dialog.
        }
    }
}
