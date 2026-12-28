using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Localization;

namespace RudhraLekha.UI.Components;

/// <summary>An editor with a party box, from which a party that isn't in the books yet can be added.</summary>
public abstract class PartyEntryForm : BookForm
{
    private (Guid Company, SavePartyRequest Request)? _newParty;

    /// <summary>What was typed in the party box when no party matches it; the box itself drops such a name.</summary>
    protected string? UnknownName { get; private set; }

    protected void NoteSearch(string? text, bool found)
    {
        var name = found || string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        if (name == UnknownName) return;
        UnknownName = name;
        StateHasChanged();
    }

    protected void ForgetUnknownName() => UnknownName = null;

    /// <summary>
    /// Adds the unknown name as a party. The form is busy meanwhile, as it is for Save, and a reply that comes
    /// after another record was opened gives null, so that it can't end up in that record.
    /// </summary>
    protected async Task<PartyDto?> AddUnknownPartyAsync(PartyType type)
    {
        if (!IsLoaded || Current is not { Busy: false } page || UnknownName is not { } name
            || !Session.Can(MasterRules.PartyPermission(type, EntryAction.Create)))
        {
            return null;
        }

        SaveError = null;
        var request = new SavePartyRequest(name, type.ToString());
        if (MasterValidation.Validate(request, Strings.ForValidation()) is { Count: > 0 } errors)
        {
            SaveError = string.Join(" ", errors.Values.SelectMany(e => e));
            return null;
        }

        // The same ID when a lost reply is retried, so that the party isn't added twice.
        if (_newParty is not { } last || last.Company != page.CompanyId || last.Request.Name != name || last.Request.PartyType != request.PartyType)
        {
            _newParty = last = (page.CompanyId, request with { Id = Guid.CreateVersion7() });
        }

        page.Busy = true;
        try
        {
            var result = await Data.AddPartyAsync(page.CompanyId, last.Request);
            if (Current != page) return null;
            if (!result.Ok)
            {
                SaveError = result.Error;
                return null;
            }

            _newParty = null;
            UnknownName = null;
            Snackbar.Add(Strings["Parties.Form.Saved", result.Value!.Name], MudBlazor.Severity.Success);
            return result.Value;
        }
        finally
        {
            page.Busy = false;
        }
    }
}
