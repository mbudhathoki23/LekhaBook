using System.Globalization;

namespace RudhraLekha.UI.Services;

/// <summary>
/// Carries the entry just saved to the list in the browser's history state, so the list can point it out.
/// The state stays with the history entry, so it expires: coming back to the list later shows nothing.
/// </summary>
public static class SavedEntryNotice
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);

    public static string For(Guid id, DateTimeOffset now) =>
        string.Create(CultureInfo.InvariantCulture, $"saved:{id:N}:{now.ToUnixTimeMilliseconds()}");

    public static Guid? Read(string? state, DateTimeOffset now)
    {
        if (state?.Split(':') is not ["saved", var id, var time]
            || !Guid.TryParseExact(id, "N", out var saved)
            || !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds))
        {
            return null;
        }

        var age = now.ToUnixTimeMilliseconds() - milliseconds;
        return age >= 0 && age <= Lifetime.TotalMilliseconds ? saved : null;
    }
}
