using Microsoft.JSInterop;

namespace RudhraLekha.UI.Services;

internal static class BrowserInterop
{
    public static bool IsUnavailable(Exception error) =>
        error is JSDisconnectedException or OperationCanceledException or ObjectDisposedException;

    /// <summary>Release the reference even if navigation interrupts the JavaScript cleanup call.</summary>
    public static async ValueTask ReleaseAsync(this IJSObjectReference? reference,
        string? cleanup = null, params object?[] args)
    {
        if (reference is null) return;
        try
        {
            await using (reference)
            {
                if (cleanup is not null) await reference.InvokeVoidAsync(cleanup, args);
            }
        }
        catch (Exception ex) when (IsUnavailable(ex))
        {
            // A page reload can cancel either the cleanup call or the release of its handle.
        }
    }
}
