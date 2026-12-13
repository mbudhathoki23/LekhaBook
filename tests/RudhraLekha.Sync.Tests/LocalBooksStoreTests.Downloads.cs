using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;

namespace RudhraLekha.Sync.Tests;

public sealed partial class LocalBooksStoreTests
{
    [Theory]
    [InlineData("unknown")]
    [InlineData("backwards")]
    [InlineData("past-end")]
    [InlineData("out-of-order")]
    [InlineData("empty-id")]
    public async Task Invalid_downloads_do_not_advance_or_rewind_the_checkpoint(string invalid)
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        await using var db = _dbFactory.CreateDbContext();
        db.SyncCheckpoints.Add(new SyncCheckpoint { CompanyId = company, LastPulledVersion = 7 });
        await db.SaveChangesAsync();
        var id = invalid == "empty-id" ? Guid.Empty : Guid.CreateVersion7();
        var category = new PartyCategory { Id = id, CompanyId = company, Name = "Retail" };
        var row = new PulledRow(SyncEntityType.PartyCategory, id, 9, DateTime.UtcNow, _userId, null, false, JsonSerializer.Serialize(category));
        var response = invalid switch
        {
            "unknown" => new PullResponse(9, [row with { EntityType = "UnknownRecord" }]),
            "backwards" => new PullResponse(5, []),
            "past-end" => new PullResponse(8, [row]),
            "out-of-order" => new PullResponse(9, [row, row with { Version = 8 }]),
            _ => new PullResponse(9, [row]),
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.ApplyDownloadAsync(company, _userId, "Shop", 7, response));
        Assert.Equal(7, await _store.LastPulledVersionAsync(company));
        Assert.False(await db.PartyCategories.AnyAsync());
    }

    [Fact]
    public async Task Resetting_a_checkpoint_during_a_pull_discards_the_obsolete_result()
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        await using var db = _dbFactory.CreateDbContext();
        db.SyncCheckpoints.Add(new SyncCheckpoint { CompanyId = company, LastPulledVersion = 5 });
        await db.SaveChangesAsync();
        var start = await _store.LastPulledVersionAsync(company);
        await db.SyncCheckpoints.ExecuteUpdateAsync(u => u.SetProperty(c => c.LastPulledVersion, 0));
        var category = new PartyCategory { CompanyId = company, Name = "Retail" };
        var row = new PulledRow(SyncEntityType.PartyCategory, category.Id, 6, DateTime.UtcNow, _userId, null, false, JsonSerializer.Serialize(category));

        Assert.Empty(await _store.ApplyDownloadAsync(company, _userId, "Shop", start, new PullResponse(6, [row])));
        Assert.Equal(0, await _store.LastPulledVersionAsync(company));
        Assert.False(await db.PartyCategories.AnyAsync());
    }

    [Fact]
    public async Task A_failed_checkpoint_save_keeps_the_receipt_its_index_and_the_prior_cursor()
    {
        var (company, entry) = await NewEntryAsync();
        var saved = await _store.SaveLocalAttachmentAsync(company, entry, "bill.jpg", "image/jpeg", [1], _userId, pendingUpload: false);
        await using var db = _dbFactory.CreateDbContext();
        var file = await db.LocalAttachmentFiles.AsNoTracking().SingleAsync();
        var receipt = await db.Attachments.AsNoTracking().SingleAsync(a => a.Id == saved.Value!.Id);
        var deletion = new PulledRow(SyncEntityType.Attachment, receipt.Id, 1, DateTime.UtcNow, _userId, null, true, JsonSerializer.Serialize(receipt));
        var response = new PullResponse(1, [deletion]);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_checkpoint BEFORE INSERT ON SyncCheckpoints BEGIN SELECT RAISE(ABORT, 'blocked'); END;");

        await Assert.ThrowsAsync<DbUpdateException>(() => _store.ApplyDownloadAsync(company, _userId, "Shop", 0, response));
        Assert.True(File.Exists(file.LocalPath));
        Assert.True(await db.LocalAttachmentFiles.AnyAsync());
        Assert.False((await db.Attachments.AsNoTracking().SingleAsync()).IsDeleted);
        Assert.Equal(0, await _store.LastPulledVersionAsync(company));

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_checkpoint;");
        Assert.Single(await _store.ApplyDownloadAsync(company, _userId, "Shop", 0, response));
        Assert.False(File.Exists(file.LocalPath));
        Assert.False(await db.LocalAttachmentFiles.AnyAsync());
        Assert.True((await db.Attachments.AsNoTracking().SingleAsync()).IsDeleted);
        Assert.Equal(1, await _store.LastPulledVersionAsync(company));
    }
}
