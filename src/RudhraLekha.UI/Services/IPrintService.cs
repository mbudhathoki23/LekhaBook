using Microsoft.JSInterop;

namespace RudhraLekha.UI.Services;

/// <summary>Prints the page on screen; the print styles leave out everything but the document.</summary>
public interface IPrintService
{
    /// <param name="title">The name of the print job, and of the file when it is saved as a PDF.</param>
    Task PrintAsync(string title);
}

/// <summary>The browser's own print dialog, for the web app and Windows. Android's web view has none.</summary>
public sealed class BrowserPrintService(IJSRuntime js) : IPrintService
{
    public async Task PrintAsync(string title)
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
