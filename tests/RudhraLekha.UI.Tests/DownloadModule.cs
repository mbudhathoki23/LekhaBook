using Microsoft.JSInterop;

namespace RudhraLekha.UI.Tests;

internal sealed class DownloadModule : IJSRuntime, IJSObjectReference
{
    public List<string> Files { get; } = [];
    public bool FailDownload { get; set; }
    public bool CancelDisposal { get; set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, default, args);

    public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        if (identifier == "import" && args?[0] is "./_content/RudhraLekha.UI/js/download.js")
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return (TValue)(object)this;
        }

        if (identifier is "saveText" or "saveJson")
        {
            if (FailDownload) throw new JSException("Download unavailable");
            Files.Add(Assert.IsType<string>(args![1]));
        }

        return default!;
    }

    public ValueTask DisposeAsync() => CancelDisposal
        ? ValueTask.FromCanceled(new CancellationToken(canceled: true))
        : ValueTask.CompletedTask;
}
