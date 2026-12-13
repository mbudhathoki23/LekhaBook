using RudhraLekha.Domain;

namespace RudhraLekha.UI.Components;

/// <summary>State shared by the party, account and transaction editors.</summary>
public abstract class BookForm : BookPage
{
    protected EnterNavForm? Form { get; set; }
    protected string? SaveError { get; set; }
    protected Dictionary<string, string[]> Errors { get; set; } = [];
    protected bool IsNew => RecordId is null;
    protected bool DateLocked => Session.Can(Permission.RestrictLockDate);

    /// <summary>A lost response can be retried with the same ID until the user starts a fresh draft.</summary>
    protected Guid DraftId { get; private set; }

    protected bool Has(string key) => Errors.ContainsKey(key);
    protected string? ErrorOf(string key) => Errors.TryGetValue(key, out var errors) ? string.Join(" ", errors) : null;

    protected sealed override Task ReadAsync(Selection page)
    {
        BeginDraft();
        return ReadFormAsync(page);
    }

    protected abstract Task ReadFormAsync(Selection page);

    protected void BeginDraft()
    {
        DraftId = Guid.CreateVersion7();
        SaveError = null;
        Errors = [];
    }

    // A new entry left on the device's today uses the company's current date (D12).
    protected DateOnly? OpeningDate(DateTime? date) =>
        DateLocked || date is null || (IsNew && date == DateTime.Today) ? null : DateOnly.FromDateTime(date.Value);
}
