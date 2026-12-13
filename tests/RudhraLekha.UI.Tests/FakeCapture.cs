using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

internal sealed class FakeCapture : IDocumentCapture
{
    public int Scans { get; private set; }
    public DocumentCapabilities Capabilities => new(true, true);

    public TaskCompletionSource<CapturedDocument?>? Pending { get; set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<CapturedDocument?> TakePhotoAsync(CancellationToken ct = default)
    {
        Started.TrySetResult();
        return Pending?.Task ?? Task.FromResult<CapturedDocument?>(new("photo.jpg", "image/jpeg", [1]));
    }

    public Task<CapturedDocument?> ScanPageAsync(CancellationToken ct = default)
    {
        Scans++;
        return Task.FromResult<CapturedDocument?>(new("scan.pdf", "application/pdf", [2]));
    }
}
