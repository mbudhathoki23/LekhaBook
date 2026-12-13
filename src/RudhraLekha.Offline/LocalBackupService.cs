using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>Portable JSON backup &amp; restore for the local SQLite database.</summary>
public sealed class LocalBackupService(LocalBooksStore store, ISessionService session) : IBackupService
{
    public bool IsAvailable => session.IsLocalMode || session.CurrentCompany is { } company && CanExport(company.CompanyId);

    private bool CanExport(Guid companyId) =>
        session.IsLocalMode || (session.Me?.Companies.FirstOrDefault(c => c.CompanyId == companyId) is { } company
            && Permission.CanExportBooks(company.Permissions));

    public async Task<ApiResult<string>> ExportCompanyJsonAsync(Guid companyId, CancellationToken ct = default)
    {
        if (!CanExport(companyId)) return new(null, "You don't have permission to export all of these books.", 403);
        var r = await store.ExportCompanyBackupJsonAsync(companyId, ct);
        return r.ToApi();
    }

    public async Task<ApiResult<CompanySummary>> ImportCompanyJsonAsync(string json, CancellationToken ct = default)
    {
        if (!session.IsLocalMode)
        {
            return new(null, "JSON restore is supported in Offline Local Mode. In Online Mode, use Import Data.", 400);
        }

        var userId = session.Me?.UserId ?? UserDatabaseFactory.LocalOfflineUserId;
        var r = await store.ImportCompanyBackupJsonAsync(json, userId, ct);
        if (r.Ok && r.Value is not null)
        {
            await session.RefreshAsync();
            await session.SelectCompanyAsync(r.Value.CompanyId);
        }
        return r.ToApi();
    }
}
