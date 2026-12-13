using RudhraLekha.Contracts;

namespace RudhraLekha.Application.Import;

/// <summary>The answer to one save: no error, or a message. <paramref name="Stop"/> means later saves would fail too.</summary>
public sealed record ImportReply(string? Error = null, bool Stop = false);

/// <summary>
/// Saves the selected rows one by one, in file order. Ids were fixed when the plan was made, so running the same
/// plan again after a lost connection can't add anything twice.
/// </summary>
public static class ImportRunner
{
    /// <summary>
    /// Returns false when it stopped early (connection lost, signed out or cancelled); the remaining rows are
    /// untouched and the plan can be run again.
    /// </summary>
    public static async Task<bool> RunAsync(
        ImportPlan plan,
        Func<SavePartyRequest, Task<ImportReply>> addParty,
        Func<CreateTransactionRequest, Task<ImportReply>> addEntry,
        Action progress,
        CancellationToken cancellationToken = default)
    {
        var pendingParties = plan.NewParties.ToDictionary(p => p.Id!.Value);
        foreach (var id in plan.SavedPartyIds())
        {
            pendingParties.Remove(id);
        }

        foreach (var row in plan.Rows.Where(r => r.Selected && !r.Saved))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            row.SaveError = null;
            var reply = new ImportReply();
            if (row.NewPartyId is { } partyId && pendingParties.TryGetValue(partyId, out var request))
            {
                reply = await addParty(request);
                if (reply.Error is null)
                {
                    pendingParties.Remove(partyId);
                    row.NewPartySaved = true;
                    if (reply.Stop || cancellationToken.IsCancellationRequested)
                    {
                        return false;
                    }
                }
            }

            if (reply.Error is null)
            {
                reply = row.Party is { } party ? await addParty(party) : await addEntry(row.Entry!);
            }

            row.SaveError = reply.Error;
            row.Saved = reply.Error is null;
            progress();
            if (reply.Stop)
            {
                return false;
            }
        }

        return true;
    }
}
