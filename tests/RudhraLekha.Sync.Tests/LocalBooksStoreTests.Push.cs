using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;

namespace RudhraLekha.Sync.Tests;

public sealed partial class LocalBooksStoreTests
{
    [Fact]
    public async Task A_save_waiting_behind_sync_cannot_write_to_a_different_users_books()
    {
        var (company, entry) = await NewEntryAsync();
        var another = Guid.CreateVersion7();
        _dbFactory.OpenForUser(another);
        Task<LocalResult<PartyDto>> party;
        Task<LocalResult<MoneyAccountDto>> account;
        Task<LocalResult<bool>> cancel;
        Task<LocalResult<AttachmentDto>> proof;
        using (await _store.LockQueueAsync())
        {
            party = _store.AddPartyAsync(company, new("Buyer", "Customer"), another, enqueueOutbox: true);
            account = _store.AddMoneyAccountAsync(company, new("Till", "Cash"), another, enqueueOutbox: true);
            cancel = _store.VoidTransactionAsync(company, entry, another, enqueueOutbox: true);
            proof = _store.SaveLocalAttachmentAsync(company, entry, "bill.jpg", "image/jpeg", [1], another, pendingUpload: true);
            _dbFactory.OpenForUser(_userId);
        }

        await Task.WhenAll(party, account, cancel, proof);

        Assert.False((await party).Ok);
        Assert.False((await account).Ok);
        Assert.False((await cancel).Ok);
        Assert.False((await proof).Ok);
        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(TransactionStatus.Posted, (await db.Transactions.SingleAsync()).Status);
        Assert.False(await db.Attachments.AnyAsync());
        Assert.False(await db.Outbox.AnyAsync());
    }

    [Fact]
    public async Task A_delayed_push_reply_cannot_clear_another_users_identically_numbered_edit()
    {
        var company = Guid.CreateVersion7();
        var party = Guid.CreateVersion7();
        async Task<OutboxItem> QueueForAsync(Guid userId)
        {
            _dbFactory.OpenForUser(userId);
            await using var db = _dbFactory.CreateDbContext();
            db.Companies.Add(new Company { Id = company, Name = "Shop" });
            db.Outbox.Add(new OutboxItem
            {
                CompanyId = company,
                EntityId = party,
                EntityType = SyncEntityType.Party,
                Operation = SyncOperation.Update,
                PayloadJson = "{}",
            });
            await db.SaveChangesAsync();
            return await db.Outbox.SingleAsync();
        }

        var first = await QueueForAsync(Guid.CreateVersion7());
        var batch = await _store.ClaimChangesAsync(company, new HashSet<long>(), default);
        var second = await QueueForAsync(Guid.CreateVersion7());
        Assert.Equal(first.Id, second.Id);
        var response = new PushResponse([new(first.Id.ToString(), true, null, null, 42)]);
        var applied = await _store.RecordPushResultsAsync(company, batch, response, default);

        Assert.Empty(applied);
        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(second.Id, (await db.Outbox.SingleAsync()).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task An_accepted_change_needs_a_valid_version_before_removing_it_from_the_queue(long? version)
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        await _store.AddPartyAsync(company, new("Customer", "Customer"), _userId, enqueueOutbox: true);
        var batch = await _store.ClaimChangesAsync(company, new HashSet<long>(), default);
        var item = Assert.Single(batch);
        var response = new PushResponse([new(item.Id.ToString(), true, null, null, version)]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.RecordPushResultsAsync(company, batch, response, default));

        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(item.Id, (await db.Outbox.SingleAsync()).Id);
        Assert.Equal(0, (await db.Accounts.FindAsync(item.EntityId))!.Version);
    }

    [Fact]
    public async Task Claim_skips_conflicts_and_tried_rows_without_letting_later_edits_overtake_them()
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Retail"), _userId)).Value!.CompanyId;
        await using var db = _dbFactory.CreateDbContext();
        OutboxItem Change(Guid id) => new()
        {
            CompanyId = company,
            EntityId = id,
            EntityType = SyncEntityType.Party,
            Operation = SyncOperation.Update,
            PayloadJson = "{}",
        };

        var conflict = Change(Guid.CreateVersion7());
        conflict.LastError = "Conflict: opening balance";
        var attempted = Change(Guid.CreateVersion7());
        var ready = Enumerable.Range(0, SyncProtocol.MaxPushItems + 1).Select(_ => Change(Guid.CreateVersion7())).ToArray();
        db.Outbox.AddRange(conflict, Change(conflict.EntityId), attempted, Change(attempted.EntityId));
        db.Outbox.AddRange(ready);
        await db.SaveChangesAsync();

        var batch = await _store.ClaimChangesAsync(company, new HashSet<long> { attempted.Id }, default);
        Assert.Equal(ready.Take(SyncProtocol.MaxPushItems).Select(o => o.Id), batch.Select(o => o.Id));
        Assert.All(batch, item => Assert.Equal(1, item.Attempts));
        Assert.Equal(5, await db.Outbox.CountAsync(o => o.Attempts == 0));
    }

    [Fact]
    public async Task Push_replies_apply_once_to_the_claimed_type_and_leave_unsent_edits_intact()
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        var id = Guid.CreateVersion7();
        await _store.AddPartyCategoryAsync(companyId, new("Wholesale", id), _userId, enqueueOutbox: true);
        await _store.AddPartyAsync(companyId, new("Buyer", "Customer", Id: id), _userId, enqueueOutbox: true);
        var batch = await _store.ClaimChangesAsync(companyId, new HashSet<long>(), default);
        var party = Assert.Single(batch, o => o.EntityType == SyncEntityType.Party);
        var category = Assert.Single(batch, o => o.EntityType == SyncEntityType.PartyCategory);
        await _store.UpdatePartyAsync(companyId, id, new("Renamed", "Customer"), _userId, enqueueOutbox: true);

        await using var db = _dbFactory.CreateDbContext();
        var later = await db.Outbox.AsNoTracking().SingleAsync(o => o.Operation == SyncOperation.Update);
        var response = new PushResponse([
            new(category.Id.ToString(), true, null, null, 3),
            new(later.Id.ToString(), true, null, null, 99), // not sent
            new(party.Id.ToString(), true, null, null, 5),
            new(party.Id.ToString(), true, null, null, 88), // repeated response
        ]);

        var accepted = await _store.RecordPushResultsAsync(companyId, batch, response, default);
        Assert.Equal(2, accepted.Count);
        var pending = await db.Outbox.SingleAsync();
        Assert.Equal(later.Id, pending.Id);
        Assert.Equal(5, pending.BaseVersion);
        Assert.Equal(3, (await db.PartyCategories.FindAsync(id))!.Version);
        var account = (await db.Accounts.FindAsync(id))!;
        Assert.Equal(5, account.Version);
        Assert.Equal("Renamed", account.Name);
    }

    [Fact]
    public async Task An_unanswered_bank_create_stays_intact_and_later_edits_preserve_their_original_base_version()
    {
        var company = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Shop"), _userId)).Value!.CompanyId;
        var initial = new SaveMoneyAccountRequest("Bank", "Bank", "Owner", "100", -100m, new DateOnly(2025, 3, 1));
        var bank = (await _store.AddMoneyAccountAsync(company, initial, _userId, enqueueOutbox: true)).Value!;
        await using var db = _dbFactory.CreateDbContext();
        var create = await db.Outbox.SingleAsync();
        var initialJson = create.PayloadJson;
        create.Attempts = 1; // the reply could have been lost
        await db.SaveChangesAsync();

        var renamed = await _store.UpdateMoneyAccountAsync(company, bank.Id, initial with { Name = "Renamed" }, _userId, true);
        Assert.Equal(initial.OpeningAsOf, renamed.Value!.OpeningAsOf);
        var edit = await db.Outbox.SingleAsync(o => o.Operation == "Update");
        edit.BaseVersion = 17;
        edit.Attempts = 1;
        edit.LastError = "Refused";
        await db.SaveChangesAsync();

        var changed = await _store.UpdateMoneyAccountAsync(company, bank.Id, initial with { Name = "Till", Type = "Cash" }, _userId, true);
        Assert.True(changed.Ok, changed.Error);
        Assert.Null(changed.Value!.AccountNumber);
        Assert.Null(changed.Value.AccountHolderName);
        Assert.Equal(-100m, changed.Value.Balance);
        var items = await db.Outbox.AsNoTracking().OrderBy(o => o.Id).ToListAsync();
        Assert.Equal(["Create", "Update"], items.Select(o => o.Operation));
        Assert.Equal(initialJson, items[0].PayloadJson);
        Assert.Equal(edit.Id, items[1].Id);
        Assert.Equal(17, items[1].BaseVersion);
        Assert.Null(items[1].LastError);
        var payload = JsonSerializer.Deserialize<SyncMoneyAccountUpdatePayload>(items[1].PayloadJson, LocalBooksStore.SyncJson)!;
        Assert.Equal(bank.Id, payload.Id);
        Assert.Equal("Till", payload.Account.Name);
        Assert.Equal(initial.OpeningAsOf, payload.Account.OpeningAsOf);
    }
}
