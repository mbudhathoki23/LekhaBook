using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using MudBlazor;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Components;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Pages;

public partial class Settings
{
    private const long MaxBackupBytes = 20L * 1024 * 1024;

    private bool _disposed;
    private bool _busy;
    private CompanyLogo? _logo;
    private bool _hasLogo;

    private SessionSelection? Owner => _disposed ? null : SessionSelection.Current(Session);
    private bool CanChangeCompany => Session.Can(Permission.SettingsBusiness);

    private Task ToggleDarkModeAsync(bool dark) => Theme.SetDarkModeAsync(dark);

    private async Task ExportBackupAsync(CompanySummary company)
    {
        if (_busy || !Backup.IsAvailable || Owner is not { } owner || owner.CompanyId != company.CompanyId) return;
        _busy = true;
        try
        {
            var result = await Backup.ExportCompanyJsonAsync(company.CompanyId);
            if (Owner != owner || !Backup.IsAvailable) return;
            if (!result.Ok || result.Value is null)
            {
                Snackbar.Add(result.Error ?? Loc["Backup.Failed"], Severity.Error);
                return;
            }

            var safeName = string.Concat(company.Name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
            var fileName = $"rudhralekha-{safeName}-{DateTime.Today:yyyyMMdd}.json";
            await using var js = await JS.InvokeAsync<IJSObjectReference>("import", "./_content/RudhraLekha.UI/js/download.js");
            if (Owner != owner || !Backup.IsAvailable) return;

            await js.InvokeVoidAsync("saveJson", fileName, result.Value);
            if (Owner == owner) Snackbar.Add(Loc["Backup.Exported"], Severity.Success);
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            if (Owner == owner) Snackbar.Add(Loc["Common.DownloadFailed"], Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task OnRestoreBackupSelected(InputFileChangeEventArgs e)
    {
        if (_busy || !Backup.IsAvailable || Owner is not { LocalMode: true } owner) return;
        if (e.File.Size is <= 0 or > MaxBackupBytes)
        {
            var reason = e.File.Size > MaxBackupBytes
                ? Loc["Backup.TooLarge", MaxBackupBytes / 1024 / 1024].Value : Loc["Backup.Failed"].Value;
            Snackbar.Add(reason, Severity.Error);
            return;
        }

        _busy = true;
        try
        {
            await using var stream = e.File.OpenReadStream(MaxBackupBytes);
            using var reader = new StreamReader(stream);
            var json = await reader.ReadToEndAsync();
            if (Owner != owner || !Backup.IsAvailable) return;
            var result = await Backup.ImportCompanyJsonAsync(json);
            // A successful restore selects the new company and may already have replaced the settings page.
            if (SessionSelection.Current(Session)?.UserId != owner.UserId) return;
            if (result.Ok && result.Value is { } company)
            {
                Snackbar.Add(Loc["Backup.Restored", company.Name], Severity.Success);
            }
            else
            {
                Snackbar.Add(result.Error ?? Loc["Backup.Failed"], Severity.Error);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JSException)
        {
            if (Owner == owner) Snackbar.Add(Loc["Backup.Failed"], Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ChangeCalendarAsync(string calendar)
    {
        if (_busy || !CanChangeCompany || Owner is not { CompanyId: { } companyId } owner
            || calendar == Session.Calendar().ToString()) return;

        _busy = true;
        try
        {
            var result = await Companies.UpdateCalendarAsync(companyId, calendar);
            if (Owner != owner) return;
            if (!result.Ok)
            {
                Snackbar.Add(result.Error ?? Loc["Calendar.Failed"], Severity.Error);
                return;
            }

            await Session.RefreshAsync();
            if (Owner == owner) Snackbar.Add(Loc["Calendar.Saved"], Severity.Success);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SignOutAsync()
    {
        if (_busy) return;
        _busy = true;
        await Session.SignOutAsync();
    }

    private Task OnLogoSelected(InputFileChangeEventArgs e) => ChangeLogoAsync(e.File);

    private Task RemoveLogoAsync() => ChangeLogoAsync(null);

    private async Task ChangeLogoAsync(IBrowserFile? file)
    {
        if (_busy || !CanChangeCompany || Owner is not { CompanyId: { } companyId } owner) return;
        _busy = true;
        try
        {
            ApiResult<bool> result;
            if (file is null)
            {
                var confirmed = await Dialogs.ShowMessageBoxAsync(
                    Loc["Logo.RemoveTitle"], Loc["Logo.RemoveMessage"],
                    yesText: Loc["Logo.Remove"], cancelText: Loc["Common.Cancel"]);
                if (confirmed != true || Owner != owner || !CanChangeCompany) return;
                result = await Companies.DeleteLogoAsync(companyId);
            }
            else
            {
                var (logo, error) = await SelectedLogo.ReadAsync(file, Loc);
                if (Owner != owner || !CanChangeCompany) return;
                if (logo is null)
                {
                    Snackbar.Add(error ?? Loc["Logo.Failed"], Severity.Warning);
                    return;
                }

                result = await logo.UploadAsync(Companies, companyId, Loc);
            }

            if (Owner != owner) return;
            if (!result.Ok)
            {
                Snackbar.Add(result.Error ?? Loc["Logo.Failed"], Severity.Error);
                return;
            }

            Snackbar.Add(Loc[file is null ? "Logo.Removed" : "Logo.Updated"], Severity.Success);
            if (_logo is not null) await _logo.Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (Owner == owner) Snackbar.Add(Loc["Logo.Failed"], Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
