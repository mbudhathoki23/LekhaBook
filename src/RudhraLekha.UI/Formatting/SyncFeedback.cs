using Microsoft.Extensions.Localization;
using MudBlazor;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Formatting;

/// <summary>The app bar and the manual sync result describe the same state.</summary>
internal sealed record SyncFeedback(string Label, Severity Severity)
{
    public static SyncFeedback Describe(ISyncService sync, bool online, bool local, IStringLocalizer<SharedResource> text)
    {
        if (local || sync.State == SyncState.LocalOnly) return new(text["Sync.LocalOnlyChip"], Severity.Normal);
        if (!online || sync.State == SyncState.Offline)
        {
            var label = sync.PendingCount > 0 ? text["Sync.OfflinePending", sync.PendingCount] : text["Sync.Offline"];
            return new(label, Severity.Warning);
        }

        if (sync.State == SyncState.Syncing) return new(text["Sync.Syncing"], Severity.Info);
        if (sync.ProblemCount > 0) return new(text["Sync.NotUploaded", sync.ProblemCount], Severity.Error);
        if (sync.State == SyncState.Error || sync.LastError is not null) return new(text["Sync.Error"], Severity.Error);
        if (sync.PendingCount > 0 || sync.State == SyncState.Pending) return new(text["Sync.Pending", sync.PendingCount], Severity.Info);
        return new(text["Sync.OnlineSynced"], Severity.Success);
    }
}
