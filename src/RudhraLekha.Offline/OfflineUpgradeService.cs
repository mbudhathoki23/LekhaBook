using Microsoft.EntityFrameworkCore;
using RudhraLekha.Client;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>
/// Upgrades a device's Offline Local Mode data into a synced Online Cloud account:
/// authenticates, migrates all local companies atomically &amp; idempotently, uploads logos &amp; attachments,
/// then switches to Online-Synced Mode and pulls the confirmed server state.
/// </summary>
public sealed class OfflineUpgradeService(
    UserDatabaseFactory databases,
    string filesRoot,
    ISessionService session,
    CompanyApi companyApi,
    ApiAttachmentService remoteAttachments,
    ISyncService sync) : IOfflineUpgradeService
{
    public bool IsAvailable => true;

    private LocalBooksStore CreateLocalOfflineStore() =>
        new(new FixedUserDbFactory(databases, UserDatabaseFactory.LocalOfflineUserId), filesRoot);

    public async Task<OfflineLocalSummary> GetLocalSummaryAsync(CancellationToken ct = default)
    {
        if (!databases.DatabaseExists(UserDatabaseFactory.LocalOfflineUserId))
        {
            return new OfflineLocalSummary(0, 0, 0, 0, 0);
        }

        var summary = await CreateLocalOfflineStore().GetSummaryAsync(ct);
        return new OfflineLocalSummary(summary.Companies, summary.Parties, summary.MoneyAccounts, summary.Transactions, summary.Attachments);
    }

    private async Task<(List<LocalCompanyMigrationBundle> Bundles, UpgradeResult? Problem)> PrepareAsync(
        Action<string>? onProgress, CancellationToken ct)
    {
        onProgress?.Invoke("Reading your offline books…");
        var bundles = await CreateLocalOfflineStore().BuildMigrationBundlesAsync(ct);
        if (bundles.Count == 0) return (bundles, new UpgradeResult(false, "There are no offline businesses to upload."));
        var missing = bundles.Sum(b => b.MissingFiles);
        if (missing > 0)
        {
            return (bundles, new UpgradeResult(false,
                $"{missing} receipt or logo file(s) could not be found on this device. Your offline books are unchanged."));
        }

        return (bundles, null);
    }

    public async Task<UpgradeResult> UpgradeWithNewAccountAsync(
        string displayName, string email, string password, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var (bundles, problem) = await PrepareAsync(onProgress, ct);
        if (problem is not null) return problem;

        onProgress?.Invoke("Creating your online account…");
        var reg = await session.RegisterAsync(displayName, email, password, returnUrl: null);
        if (!reg.Ok)
        {
            return new UpgradeResult(false, reg.Error);
        }

        return await UploadBundlesAndFinishAsync(bundles, onProgress, ct);
    }

    public async Task<UpgradeResult> UpgradeWithExistingAccountAsync(
        string email, string password, string? twoFactorCode = null, string? recoveryCode = null,
        Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var (bundles, problem) = await PrepareAsync(onProgress, ct);
        if (problem is not null) return problem;

        onProgress?.Invoke("Signing in to your online account…");
        var signIn = await session.SignInAsync(email, password, returnUrl: null, twoFactorCode, recoveryCode);
        if (signIn.RequiresTwoFactor)
        {
            return new UpgradeResult(false, RequiresTwoFactor: true);
        }

        if (!signIn.Ok)
        {
            return new UpgradeResult(false, signIn.Error);
        }

        return await UploadBundlesAndFinishAsync(bundles, onProgress, ct);
    }

    private async Task<UpgradeResult> UploadBundlesAndFinishAsync(
        List<LocalCompanyMigrationBundle> bundles, Action<string>? onProgress, CancellationToken ct)
    {
        var finished = false;
        try
        {
            var result = await UploadBundlesAsync(bundles, onProgress, ct);
            finished = result.Ok;
            return result;
        }
        finally
        {
            // Until everything is online, the books on this device stay the ones in use and the upgrade can be tried again.
            if (!finished)
            {
                await sync.WaitUntilIdleAsync(CancellationToken.None);
                await session.ReturnToLocalModeAsync();
            }
        }
    }

    private async Task<UpgradeResult> UploadBundlesAsync(
        List<LocalCompanyMigrationBundle> bundles, Action<string>? onProgress, CancellationToken ct)
    {
        int companiesMigrated = 0;
        int transactionsMigrated = 0;
        int attachmentsUploaded = 0;
        int failedFiles = 0;
        Guid? firstCompanyId = null;

        for (var i = 0; i < bundles.Count; i++)
        {
            var bundle = bundles[i];
            onProgress?.Invoke($"Uploading business {i + 1} of {bundles.Count}: {bundle.Snapshot.Name}…");
            var res = await companyApi.MigrateOfflineCompanyAsync(bundle.Snapshot);
            if (!res.Ok || res.Value is null)
            {
                return new UpgradeResult(false,
                    $"Could not upload '{bundle.Snapshot.Name}': {res.Error ?? "Unknown error"}. You can retry safely — already uploaded businesses will not duplicate.",
                    CompaniesMigrated: companiesMigrated,
                    TransactionsMigrated: transactionsMigrated,
                    AttachmentsUploaded: attachmentsUploaded);
            }

            firstCompanyId ??= res.Value.Company.CompanyId;
            companiesMigrated++;
            transactionsMigrated += res.Value.TransactionsMigrated;

            // Upload company logo if present
            if (bundle.LogoPath is { } logoPath && bundle.LogoContentType is { } logoType)
            {
                onProgress?.Invoke($"Uploading logo for {bundle.Snapshot.Name}…");
                if (!File.Exists(logoPath))
                {
                    failedFiles++;
                }
                else
                {
                    await using var logoStream = File.OpenRead(logoPath);
                    var logo = await companyApi.UploadLogoAsync(bundle.Snapshot.CompanyId, logoStream, Path.GetFileName(logoPath), logoType);
                    if (!logo.Ok) failedFiles++;
                }
            }

            // Upload local attachments for posted entries
            if (bundle.Attachments.Count > 0)
            {
                onProgress?.Invoke($"Uploading {bundle.Attachments.Count} attachment(s) for {bundle.Snapshot.Name}…");
                var uploader = new ReceiptUploader(bundle.Snapshot.CompanyId, remoteAttachments, []);
                foreach (var att in bundle.Attachments)
                {
                    if (await uploader.UploadAsync(att, ct) is null) failedFiles++;
                    else attachmentsUploaded++;
                }
            }
        }

        // Nothing is put away while something is still only on this device.
        if (failedFiles > 0)
        {
            return new UpgradeResult(false,
                $"{failedFiles} photo or logo file(s) could not be uploaded. Your offline books are kept on this device. " +
                "Try the upgrade again, signing in with the same account.",
                CompaniesMigrated: companiesMigrated,
                TransactionsMigrated: transactionsMigrated,
                AttachmentsUploaded: attachmentsUploaded);
        }

        onProgress?.Invoke("Syncing your cloud books to this device…");
        await session.RefreshAsync();
        if (firstCompanyId is { } cid)
        {
            await session.SelectCompanyAsync(cid);
        }

        // Selecting a company may already have triggered a background sync. Verify that a complete
        // download succeeded for this company before putting away the only working offline database.
        await sync.WaitUntilIdleAsync(ct);
        await sync.SyncNowAsync(ct);
        await sync.WaitUntilIdleAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (firstCompanyId is null || session.CurrentCompany?.CompanyId != firstCompanyId
            || sync.State is SyncState.Offline or SyncState.Error || sync.LastError is not null)
        {
            return new UpgradeResult(false,
                "Your books are uploaded, but the download could not be confirmed. Your offline books are kept on this device. Try again with the same account.",
                CompaniesMigrated: companiesMigrated,
                TransactionsMigrated: transactionsMigrated,
                AttachmentsUploaded: attachmentsUploaded);
        }

        try
        {
            var localDbPath = databases.FilePathFor(UserDatabaseFactory.LocalOfflineUserId);
            if (File.Exists(localDbPath))
            {
                var archivePath = $"{localDbPath}.upgraded-{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
                File.Move(localDbPath, archivePath, overwrite: true);
            }
        }
        catch (IOException)
        {
            // File may still be releasing a pooled SQLite handle; safe to leave in place.
        }

        onProgress?.Invoke("Upgrade complete! Your books are now synced in the cloud.");
        return new UpgradeResult(true,
            CompaniesMigrated: companiesMigrated,
            TransactionsMigrated: transactionsMigrated,
            AttachmentsUploaded: attachmentsUploaded);
    }

    private sealed class FixedUserDbFactory(UserDatabaseFactory inner, Guid userId) : IDbContextFactory<SqliteDbContext>
    {
        public SqliteDbContext CreateDbContext() => inner.CreateDbContextForUser(userId);
    }
}
