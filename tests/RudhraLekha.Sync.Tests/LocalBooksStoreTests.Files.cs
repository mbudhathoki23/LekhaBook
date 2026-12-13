using Microsoft.EntityFrameworkCore;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;

namespace RudhraLekha.Sync.Tests;

public sealed partial class LocalBooksStoreTests
{
    private string FilesRoot => Path.Combine(_tempDir, "attachments");

    [Fact]
    public async Task A_receipt_name_that_would_fail_on_the_server_cannot_enter_the_upload_queue()
    {
        var (company, entry) = await NewEntryAsync();
        var reply = await _store.SaveLocalAttachmentAsync(company, entry, new string('a', 257) + ".jpg",
            "image/jpeg", [1], _userId, pendingUpload: true);

        Assert.False(reply.Ok);
        await using var db = _dbFactory.CreateDbContext();
        Assert.False(await db.Attachments.AnyAsync());
        Assert.False(await db.LocalAttachmentFiles.AnyAsync());
    }

    [Fact]
    public async Task A_failed_receipt_insert_leaves_no_unindexed_file()
    {
        var (company, entry) = await NewEntryAsync();
        await using var db = _dbFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_file BEFORE INSERT ON LocalAttachmentFiles BEGIN SELECT RAISE(ABORT, 'blocked'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => _store.SaveLocalAttachmentAsync(
            company, entry, "bill.jpg", "image/jpeg", [1, 2, 3], _userId, pendingUpload: true));

        Assert.Empty(Directory.GetFiles(FilesRoot, "*", SearchOption.AllDirectories));
        Assert.False(await db.Attachments.AnyAsync());
        Assert.False(await db.LocalAttachmentFiles.AnyAsync());
    }

    [Fact]
    public async Task A_failed_logo_replacement_keeps_only_the_original_file()
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        Assert.True((await _store.SaveLocalLogoAsync(company, [1], "image/jpeg")).Ok);
        await using var db = _dbFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_logo BEFORE UPDATE ON Companies BEGIN SELECT RAISE(ABORT, 'blocked'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => _store.SaveLocalLogoAsync(company, [2], "image/png"));
        Assert.Equal(new byte[] { 1 }, (await _store.GetLocalLogoAsync(company)).Value!.Content);
        Assert.Single(Directory.GetFiles(FilesRoot, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("save")]
    [InlineData("delete")]
    [InlineData("calendar")]
    [InlineData("metadata")]
    public async Task A_queued_change_to_company_settings_cannot_affect_the_next_device_user(string change)
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop", Calendar: "BS"), _userId)).Value!.CompanyId;
        var details = (await _store.GetCompanyDetailsAsync(company)).Value!;
        var other = Guid.CreateVersion7();
        _dbFactory.OpenForUser(other);
        await _store.EnsureCompanyMetadataAsync(details);
        Assert.True((await _store.SaveLocalLogoAsync(company, [1], "image/jpeg")).Ok);
        _dbFactory.OpenForUser(_userId);

        Task pending;
        using (await _store.LockQueueAsync())
        {
            pending = change switch
            {
                "save" => _store.SaveLocalLogoAsync(company, [2], "image/jpeg"),
                "delete" => _store.DeleteLocalLogoAsync(company),
                "calendar" => _store.UpdateCalendarAsync(company, "AD"),
                _ => _store.EnsureCompanyMetadataAsync(details with { Name = "Previous user" }),
            };
            Assert.False(pending.IsCompleted);
            _dbFactory.OpenForUser(other);
        }

        await pending;
        var result = (await _store.GetCompanyDetailsAsync(company)).Value!;
        Assert.Equal("Shop", result.Name);
        Assert.Equal("BS", result.Calendar);
        Assert.True(result.HasLogo);
        Assert.Equal(new byte[] { 1 }, (await _store.GetLocalLogoAsync(company)).Value!.Content);
    }

    [Fact]
    public async Task Revocation_clears_only_the_logo_of_the_revoked_company_and_user()
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        var details = (await _store.GetCompanyDetailsAsync(company)).Value!;
        Assert.True((await _store.SaveLocalLogoAsync(company, [1], "image/jpeg")).Ok);
        var other = Guid.CreateVersion7();
        _dbFactory.OpenForUser(other);
        await _store.EnsureCompanyMetadataAsync(details);
        Assert.True((await _store.SaveLocalLogoAsync(company, [2], "image/jpeg")).Ok);

        await _store.RevokeCompanyAsync(company, other);

        Assert.Single(Directory.GetFiles(FilesRoot, "*", SearchOption.AllDirectories));
        _dbFactory.OpenForUser(_userId);
        Assert.Equal(new byte[] { 1 }, (await _store.GetLocalLogoAsync(company)).Value!.Content);
    }

    [Fact]
    public async Task Downloading_the_same_receipt_for_two_users_does_not_overwrite_the_first_copy()
    {
        var company = Guid.CreateVersion7();
        var receipt = Guid.CreateVersion7();
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        async Task<string> DownloadAsync(Guid user, byte value)
        {
            _dbFactory.OpenForUser(user);
            await using var db = _dbFactory.CreateDbContext();
            db.Companies.Add(new Company { Id = company, Name = "Shop" });
            db.Attachments.Add(new Attachment
            {
                Id = receipt,
                CompanyId = company,
                FileName = "bill.jpg",
                ContentType = "image/jpeg",
                SizeBytes = 1,
            });
            await db.SaveChangesAsync();
            await _store.CacheDownloadedAttachmentAsync(company, receipt, "bill.jpg", [value]);
            return (await db.LocalAttachmentFiles.SingleAsync()).LocalPath;
        }

        var original = await DownloadAsync(first, 1);
        var another = await DownloadAsync(second, 2);
        Assert.NotEqual(original, another);
        Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(another));
        _dbFactory.OpenForUser(first);
        Assert.Equal(new byte[] { 1 }, (await _store.TryReadLocalAttachmentFileAsync(company, receipt))!.Content);
    }

    [Fact]
    public async Task A_receipt_download_waiting_for_the_queue_cannot_replace_a_different_users_cache()
    {
        var (company, entry) = await NewEntryAsync();
        var receipt = (await _store.SaveLocalAttachmentAsync(company, entry, "bill.jpg", "image/jpeg", [1], _userId, false)).Value!;
        _dbFactory.OpenForUser(Guid.CreateVersion7());
        Task pending;
        using (await _store.LockQueueAsync())
        {
            pending = _store.CacheDownloadedAttachmentAsync(company, receipt.Id, "bill.jpg", [2]);
            _dbFactory.OpenForUser(_userId);
        }

        await pending;
        Assert.Equal(new byte[] { 1 }, (await _store.TryReadLocalAttachmentFileAsync(company, receipt.Id))!.Content);
    }

    [Fact]
    public async Task A_waiting_sync_cannot_claim_the_next_users_outbox()
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        Assert.True((await _store.AddPartyAsync(company, new("Buyer", "Customer"), _userId, true)).Ok);
        _dbFactory.OpenForUser(Guid.CreateVersion7());
        Task<List<OutboxItem>> pending;
        using (await _store.LockQueueAsync())
        {
            pending = _store.ClaimChangesAsync(company, new HashSet<long>(), default);
            _dbFactory.OpenForUser(_userId);
        }

        Assert.Empty(await pending);
        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(0, (await db.Outbox.SingleAsync()).Attempts);
    }

    [Fact]
    public async Task A_revocation_for_a_previous_sign_in_cannot_clear_the_current_database()
    {
        var (company, entry) = await NewEntryAsync();
        var receipt = (await _store.SaveLocalAttachmentAsync(company, entry, "bill.jpg", "image/jpeg", [1], _userId, false)).Value!;
        await _store.RevokeCompanyAsync(company, Guid.CreateVersion7());
        Assert.True((await _store.GetCompanyDetailsAsync(company)).Ok);
        Assert.NotNull(await _store.TryReadLocalAttachmentFileAsync(company, receipt.Id));
    }

    [Fact]
    public async Task Existing_legacy_receipts_remain_readable_and_are_not_deleted_as_user_owned()
    {
        var (company, entry) = await NewEntryAsync();
        var receipt = (await _store.SaveLocalAttachmentAsync(company, entry, "bill.jpg", "image/jpeg", [1], _userId, false)).Value!;
        var legacyPath = Path.Combine(FilesRoot, company.ToString("N"), $"{receipt.Id:N}.jpg");
        await File.WriteAllBytesAsync(legacyPath, [2]);
        await using var db = _dbFactory.CreateDbContext();
        await db.LocalAttachmentFiles.ExecuteUpdateAsync(u => u.SetProperty(f => f.LocalPath, legacyPath));
        Assert.Equal(new byte[] { 2 }, (await _store.TryReadLocalAttachmentFileAsync(company, receipt.Id))!.Content);
        Assert.Single(Assert.Single(await _store.BuildMigrationBundlesAsync()).Attachments);

        await _store.RevokeCompanyAsync(company, _userId);

        Assert.True(File.Exists(legacyPath));
        Assert.False(await db.LocalAttachmentFiles.AnyAsync());
    }

    [Fact]
    public async Task A_late_download_cannot_overwrite_a_pending_local_upload()
    {
        var (company, entry) = await NewEntryAsync();
        var receipt = (await _store.SaveLocalAttachmentAsync(
            company, entry, "bill.jpg", "image/jpeg", [1, 2, 3], _userId, pendingUpload: true)).Value!;
        await _store.CacheDownloadedAttachmentAsync(company, receipt.Id, "bill.jpg", [4, 5, 6]);

        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(UploadStatus.Pending, (await db.LocalAttachmentFiles.SingleAsync()).UploadStatus);
        Assert.Equal(new byte[] { 1, 2, 3 }, (await _store.TryReadLocalAttachmentFileAsync(company, receipt.Id))!.Content);
    }

    [Fact]
    public async Task An_obsolete_file_index_cannot_read_or_export_a_different_companys_file()
    {
        var (company, entry) = await NewEntryAsync();
        var receipt = (await _store.SaveLocalAttachmentAsync(
            company, entry, "bill.jpg", "image/jpeg", [1], _userId, pendingUpload: true)).Value!;
        var other = Directory.CreateDirectory(Path.Combine(FilesRoot, Guid.CreateVersion7().ToString("N")));
        var otherPath = Path.Combine(other.FullName, "bill.jpg");
        await File.WriteAllBytesAsync(otherPath, [2]);
        await using var db = _dbFactory.CreateDbContext();
        await db.LocalAttachmentFiles.ExecuteUpdateAsync(u => u.SetProperty(f => f.LocalPath, otherPath));

        Assert.Null(await _store.TryReadLocalAttachmentFileAsync(company, receipt.Id));
        var bundle = Assert.Single(await _store.BuildMigrationBundlesAsync());
        Assert.Empty(bundle.Attachments);
        Assert.Equal(1, bundle.MissingFiles);
        Assert.True(File.Exists(otherPath));
    }

    private async Task<(Guid Company, Guid Entry)> NewEntryAsync()
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        var cash = (await _store.GetMoneyAccountsAsync(company)).Value!.Single(a => a.Name == "Cash");
        var party = (await _store.AddPartyAsync(company, new("Buyer", "Customer"), _userId, enqueueOutbox: false)).Value!;
        var entry = (await _store.AddTransactionAsync(company, new("PaymentIn", null, 10m, party.Id, cash.Id),
            _userId, enqueueOutbox: false)).Value!;
        return (company, entry.Id);
    }
}
