using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;

namespace RudhraLekha.Sync.Tests;

/// <summary>
/// End-to-end tests for LocalBooksStore: Offline Local Mode, Online-Synced Outbox coalescing,
/// attachments on local storage, conflict management, portable JSON backup/restore, and cloud migration bundles.
/// </summary>
public sealed partial class LocalBooksStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly UserDatabaseFactory _dbFactory;
    private readonly LocalBooksStore _store;
    private readonly Guid _userId = UserDatabaseFactory.LocalOfflineUserId;
    private static readonly HashSet<PartyType> AllPartyTypes = [PartyType.Customer, PartyType.Supplier];
    private static readonly HashSet<TransactionType> AllTxnTypes = [.. Enum.GetValues<TransactionType>()];

    public LocalBooksStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lekhabook-local-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbFactory = new UserDatabaseFactory(_tempDir);
        _dbFactory.OpenForUser(_userId);
        _store = new LocalBooksStore(_dbFactory, Path.Combine(_tempDir, "attachments"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task Offline_books_are_found_whoever_is_signed_in()
    {
        var provider = new RudhraLekha.Offline.DeviceLocalSessionProvider(_store, _dbFactory);
        Assert.False(await provider.HasCompaniesAsync());
        await _store.CreateLocalCompanyAsync(new("Retail"), _userId);

        _dbFactory.OpenForUser(null);
        Assert.True(await provider.HasCompaniesAsync());
        _dbFactory.OpenForUser(Guid.CreateVersion7());
        Assert.True(await provider.HasCompaniesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discarding_a_category_preserves_an_unrelated_party_with_the_same_id(bool otherCompany)
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new("Retail"), _userId)).Value!.CompanyId;
        var partyCompany = otherCompany
            ? (await _store.CreateLocalCompanyAsync(new("Services"), _userId)).Value!.CompanyId
            : companyId;
        var id = Guid.CreateVersion7();
        var category = await _store.AddPartyCategoryAsync(companyId, new("Wholesale", id), _userId, enqueueOutbox: true);
        var party = await _store.AddPartyAsync(partyCompany, new("Buyer", "Customer", Id: id), _userId, enqueueOutbox: true);
        Assert.True(category.Ok && party.Ok);

        await using var db = _dbFactory.CreateDbContext();
        var change = await db.Outbox.SingleAsync(o => o.EntityType == SyncEntityType.PartyCategory);
        await _store.DiscardOutboxItemAsync(change.Id);

        Assert.False(await db.PartyCategories.AnyAsync(c => c.Id == id));
        Assert.True((await _store.GetPartyAsync(partyCompany, id, AllPartyTypes)).Ok);
        Assert.Equal(SyncEntityType.Party, (await db.Outbox.SingleAsync()).EntityType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discarding_a_category_clears_the_reference_in_the_pending_party(bool createdOffline)
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        var category = await _store.AddPartyCategoryAsync(companyId, new("Trade"), _userId, enqueueOutbox: true);
        var request = new SavePartyRequest("Buyer", "Customer", CategoryId: category.Value!.Id);
        var party = await _store.AddPartyAsync(companyId, request, _userId, enqueueOutbox: createdOffline);
        if (!createdOffline)
        {
            var edit = await _store.UpdatePartyAsync(companyId, party.Value!.Id, request, _userId, enqueueOutbox: true);
            Assert.True(edit.Ok, edit.Error);
        }

        await using var db = _dbFactory.CreateDbContext();
        var change = await db.Outbox.SingleAsync(o => o.EntityType == SyncEntityType.PartyCategory);
        await _store.DiscardOutboxItemAsync(change.Id);

        var pending = await db.Outbox.SingleAsync();
        var queuedParty = createdOffline
            ? JsonSerializer.Deserialize<SavePartyRequest>(pending.PayloadJson, LocalBooksStore.SyncJson)!
            : JsonSerializer.Deserialize<SyncPartyUpdatePayload>(pending.PayloadJson, LocalBooksStore.SyncJson)!.Party;
        Assert.Null((await db.Accounts.FindAsync(party.Value!.Id))!.PartyCategoryId);
        Assert.Null(queuedParty.CategoryId);
        Assert.Equal(request.Name, queuedParty.Name);
    }

    [Fact]
    public async Task Discarding_a_party_keeps_receipts_until_the_whole_change_is_committed()
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        var cash = (await _store.GetMoneyAccountsAsync(companyId)).Value!.Single(a => a.Name == "Cash");
        var party = (await _store.AddPartyAsync(companyId, new("Buyer", "Customer"), _userId, enqueueOutbox: true)).Value!;
        var entry = (await _store.AddTransactionAsync(companyId, new("PaymentIn", null, 10m, party.Id, cash.Id),
            _userId, enqueueOutbox: true)).Value!;
        var receipt = (await _store.SaveLocalAttachmentAsync(companyId, entry.Id, "receipt.png", "image/png",
            [1, 2, 3], _userId, pendingUpload: true)).Value!;

        await using var db = _dbFactory.CreateDbContext();
        var change = await db.Outbox.SingleAsync(o => o.EntityType == SyncEntityType.Party);
        var path = (await db.LocalAttachmentFiles.SingleAsync()).LocalPath;
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_delete BEFORE DELETE ON Accounts BEGIN SELECT RAISE(ABORT, 'blocked'); END;");

        await Assert.ThrowsAsync<DbUpdateException>(() => _store.DiscardOutboxItemAsync(change.Id));
        Assert.True(File.Exists(path));
        Assert.NotNull(await _store.TryReadLocalAttachmentFileAsync(companyId, receipt.Id));
        Assert.Equal(2, await db.Outbox.CountAsync());

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_delete;");
        await _store.DiscardOutboxItemAsync(change.Id);
        Assert.False(File.Exists(path));
        Assert.False(await db.Outbox.AnyAsync());
        Assert.False(await db.Transactions.AnyAsync());
        Assert.False(await db.Attachments.AnyAsync());
        Assert.False(await db.LocalAttachmentFiles.AnyAsync());
    }

    [Fact]
    public async Task Party_detail_ignores_a_category_belonging_to_another_company()
    {
        var first = (await _store.CreateLocalCompanyAsync(new("First"), _userId)).Value!.CompanyId;
        var second = (await _store.CreateLocalCompanyAsync(new("Second"), _userId)).Value!.CompanyId;
        var category = await _store.AddPartyCategoryAsync(second, new("Private"), _userId, enqueueOutbox: false);
        var party = await _store.AddPartyAsync(first, new("Buyer", "Customer"), _userId, enqueueOutbox: false);

        // Exercise an inconsistent historical record without bypassing the SQLite foreign key.
        await using var db = _dbFactory.CreateDbContext();
        (await db.Accounts.FindAsync(party.Value!.Id))!.PartyCategoryId = category.Value!.Id;
        await db.SaveChangesAsync();

        var detail = await _store.GetPartyAsync(first, party.Value.Id, AllPartyTypes);
        Assert.True(detail.Ok);
        Assert.Null(detail.Value!.CategoryName);
        Assert.Null(detail.Value.CategoryId);
    }

    [Fact]
    public async Task Offline_local_mode_handles_full_bookkeeping_lifecycle_and_balances()
    {
        var created = await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Everest Traders", "9800000000", "Kathmandu", "123456789", "BS"), _userId);
        Assert.True(created.Ok, created.Error);
        var companyId = created.Value!.CompanyId;

        var moneyAccounts = (await _store.GetMoneyAccountsAsync(companyId)).Value!;
        var cash = moneyAccounts.Single(a => a.Name == "Cash");
        var bank = (await _store.AddMoneyAccountAsync(companyId, new SaveMoneyAccountRequest("Nabil Bank", "Bank", "Everest", "100200300", 10000m), _userId, enqueueOutbox: false)).Value!;
        var cust = (await _store.AddPartyAsync(companyId, new SavePartyRequest("Ram Sharma", "Customer", "9811111111", OpeningBalance: 1000m, OpeningSide: "ToReceive"), _userId, enqueueOutbox: false)).Value!;
        var fuel = (await _store.GetCategoriesAsync(companyId)).Value!.Single(c => c.Name == "Fuel");

        var today = CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);
        var payIn = await _store.AddTransactionAsync(companyId, new CreateTransactionRequest("PaymentIn", today, 400m, cust.Id, cash.Id, "Part payment"), _userId, enqueueOutbox: false);
        Assert.True(payIn.Ok, payIn.Error);
        Assert.True((await _store.AddTransactionAsync(companyId, new CreateTransactionRequest("Expense", today, 150.25m, cash.Id, fuel.Id, "Petrol"), _userId, enqueueOutbox: false)).Ok);
        Assert.True((await _store.AddTransactionAsync(companyId, new CreateTransactionRequest("TransferMoney", today, 200m, cash.Id, bank.Id, "Deposit"), _userId, enqueueOutbox: false)).Ok);
        Assert.True((await _store.AdjustBalanceAsync(companyId, cust.Id, new AdjustBalanceRequest(Increase: true, 100m, Guid.CreateVersion7(), today, "Adjustment"), _userId, enqueueOutbox: false)).Ok);

        // Customer: 1000 - 400 + 100 = 700
        var custAfter = (await _store.GetPartyAsync(companyId, cust.Id, AllPartyTypes)).Value!;
        Assert.Equal(700m, custAfter.Balance);

        // Cash: 0 + 400 - 150.25 - 200 = 49.75
        var cashAfter = (await _store.GetMoneyAccountAsync(companyId, cash.Id)).Value!;
        Assert.Equal(49.75m, cashAfter.Balance);

        // Bank: 10000 + 200 = 10200
        var bankAfter = (await _store.GetMoneyAccountAsync(companyId, bank.Id)).Value!;
        Assert.Equal(10200m, bankAfter.Balance);

        // Ledger agrees with balances
        var ledger = (await _store.GetPartyLedgerAsync(companyId, cust.Id, AllPartyTypes, AllTxnTypes)).Value!;
        Assert.Equal(700m, ledger.ClosingBalance);
        Assert.Equal(2, ledger.Lines.Count);

        // Local mode writes no outbox items
        await using var db = _dbFactory.CreateDbContext();
        Assert.Empty(await db.Outbox.ToListAsync());
    }

    [Fact]
    public async Task Outbox_coalesces_unsynced_create_edit_and_delete_cleanly()
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Sync Co"), _userId)).Value!.CompanyId;

        // 1. Create party offline -> 1 Create outbox item
        var party = (await _store.AddPartyAsync(companyId, new SavePartyRequest("Initial Name", "Customer"), _userId, enqueueOutbox: true)).Value!;
        await using (var db = _dbFactory.CreateDbContext())
        {
            var items = await db.Outbox.Where(o => o.EntityId == party.Id).ToListAsync();
            Assert.Single(items);
            Assert.Equal("Create", items[0].Operation);
        }

        // 2. Edit party before it ever synced -> coalesces into the SAME Create outbox item (no conflicting Update!)
        var updated = await _store.UpdatePartyAsync(companyId, party.Id, new SavePartyRequest("Renamed Offline", "Customer", "9841000000"), _userId, enqueueOutbox: true);
        Assert.True(updated.Ok, updated.Error);
        await using (var db = _dbFactory.CreateDbContext())
        {
            var items = await db.Outbox.Where(o => o.EntityId == party.Id).ToListAsync();
            Assert.Single(items);
            Assert.Equal("Create", items[0].Operation);
            Assert.Contains("Renamed Offline", items[0].PayloadJson);
        }

        // 3. Delete party before it ever synced -> removes the Create outbox item completely
        Assert.True((await _store.DeletePartyAsync(companyId, party.Id, _userId, enqueueOutbox: true)).Ok);
        await using (var db = _dbFactory.CreateDbContext())
        {
            Assert.Empty(await db.Outbox.Where(o => o.EntityId == party.Id).ToListAsync());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retrying_an_adjustment_with_the_same_id_posts_it_once(bool synced)
    {
        var company = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        var cash = (await _store.GetMoneyAccountsAsync(company)).Value!.Single(a => a.Name == "Cash");
        var adjustment = new AdjustBalanceRequest(true, 25m, Guid.CreateVersion7());
        Assert.True((await _store.AdjustBalanceAsync(company, cash.Id, adjustment, _userId, synced)).Ok);
        var retry = await _store.AdjustBalanceAsync(company, cash.Id, adjustment, _userId, synced);

        Assert.Equal(204, retry.StatusCode);
        Assert.Equal(25m, (await _store.GetMoneyAccountAsync(company, cash.Id)).Value!.Balance);
        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal(1, await db.Transactions.CountAsync());
        Assert.Equal(synced ? 1 : 0, await db.Outbox.CountAsync());
        var other = await _store.AdjustBalanceAsync(company, cash.Id, adjustment, Guid.CreateVersion7(), synced);
        Assert.Equal(409, other.StatusCode);
    }

    [Fact]
    public async Task Reusing_an_entry_id_cannot_replay_another_members_transaction()
    {
        var (company, entry) = await NewEntryAsync();
        await using var db = _dbFactory.CreateDbContext();
        var txn = await db.Transactions.SingleAsync();
        var request = new CreateTransactionRequest("PaymentIn", null, 10m, txn.FromAccountId, txn.ToAccountId, Id: entry);
        // A different member created this entry on the server before it was downloaded here.
        txn.CreatedBy = Guid.CreateVersion7();
        await db.SaveChangesAsync();
        var response = await _store.AddTransactionAsync(company, request, _userId, enqueueOutbox: true);
        Assert.Equal(409, response.StatusCode);
        Assert.Null(response.Value);
    }

    [Fact]
    public async Task New_entries_wait_for_the_download_lock_before_checking_their_accounts()
    {
        var (company, _) = await NewEntryAsync();
        await using var db = _dbFactory.CreateDbContext();
        var txn = await db.Transactions.SingleAsync();
        var request = new CreateTransactionRequest("PaymentIn", null, 11m, txn.FromAccountId, txn.ToAccountId);
        using var held = await _store.LockQueueAsync();
        using var cancel = new CancellationTokenSource();
        var save = _store.AddTransactionAsync(company, request, _userId, true, ct: cancel.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save);
        Assert.Equal(1, await db.Transactions.CountAsync());
        Assert.False(await db.Outbox.AnyAsync());
    }

    [Fact]
    public async Task An_unsent_adjustment_and_its_void_never_leave_the_device()
    {
        var company = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Shop"), _userId)).Value!.CompanyId;
        var cash = (await _store.GetMoneyAccountsAsync(company)).Value!.Single(a => a.Type == "Cash");
        var adjustment = new AdjustBalanceRequest(false, 25m, Guid.CreateVersion7());
        var posted = await _store.AdjustBalanceAsync(company, cash.Id, adjustment, _userId, true);
        Assert.True(posted.Ok, posted.Error);
        Assert.Equal(-25m, (await _store.GetMoneyAccountAsync(company, cash.Id)).Value!.Balance);
        await using var db = _dbFactory.CreateDbContext();
        Assert.Equal("Adjustment", (await db.Outbox.AsNoTracking().SingleAsync()).EntityType);

        var result = await _store.VoidTransactionAsync(company, adjustment.Id, _userId, true);
        Assert.True(result.Ok, result.Error);
        Assert.Empty(await db.Outbox.ToListAsync());
        Assert.Equal(0m, (await _store.GetMoneyAccountAsync(company, cash.Id)).Value!.Balance);
    }

    [Theory]
    [InlineData("missing collections")]
    [InlineData("null account")]
    [InlineData("duplicate account")]
    [InlineData("duplicate entry")]
    [InlineData("unknown type")]
    [InlineData("unknown status")]
    [InlineData("missing account")]
    [InlineData("missing category")]
    [InlineData("invalid amount")]
    [InlineData("invalid opening side")]
    public async Task Damaged_backups_fail_without_creating_partial_books(string damage)
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new("Shop"), _userId)).Value!.CompanyId;
        var bank = (await _store.GetMoneyAccountsAsync(companyId)).Value!.Single(a => a.Name == "Cash");
        var party = (await _store.AddPartyAsync(companyId, new("Buyer", "Customer"), _userId, false)).Value!;
        var posted = await _store.AddTransactionAsync(companyId, new("PaymentIn", null, 100m, party.Id, bank.Id), _userId, false);
        Assert.True(posted.Ok, posted.Error);

        var backup = Assert.Single(await _store.BuildMigrationBundlesAsync()).Snapshot;
        var txn = Assert.Single(backup.Transactions);
        var accounts = backup.Accounts.ToList();
        var index = accounts.FindIndex(a => a.Id == party.Id);
        switch (damage)
        {
            case "missing collections": backup = backup with { Accounts = null! }; break;
            case "null account": accounts.Add(null!); break;
            case "duplicate account": accounts.Add(accounts[index]); break;
            case "duplicate entry": backup = backup with { Transactions = [txn, txn] }; break;
            case "unknown type": backup = backup with { Transactions = [txn with { Type = "Unknown" }] }; break;
            case "unknown status": backup = backup with { Transactions = [txn with { Status = "Unknown" }] }; break;
            case "missing account": accounts.RemoveAt(index); break;
            case "missing category": accounts[index] = accounts[index] with { PartyCategoryId = Guid.CreateVersion7() }; break;
            case "invalid amount": backup = backup with { Transactions = [txn with { Amount = -1m }] }; break;
            case "invalid opening side": accounts[index] = accounts[index] with { OpeningSide = "Unknown" }; break;
        }

        if (damage != "missing collections") backup = backup with { Accounts = accounts };
        var result = await _store.ImportCompanyBackupJsonAsync(JsonSerializer.Serialize(backup), _userId);

        Assert.Equal(400, result.StatusCode);
        Assert.NotNull(result.Error);
        Assert.Equal(companyId, Assert.Single(await _store.ListCompaniesAsync()).CompanyId);
        Assert.Equal(1, (await _store.GetSummaryAsync()).Transactions);
    }

    [Fact]
    public async Task Editing_an_unsent_payment_keeps_one_create_with_the_resolved_date_and_normalized_fields()
    {
        var company = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Shop"), _userId)).Value!.CompanyId;
        var cash = (await _store.GetMoneyAccountsAsync(company)).Value!.Single(a => a.Type == "Cash");
        var party = (await _store.AddPartyAsync(company, new SavePartyRequest("Customer", "Customer"), _userId, false)).Value!;
        var initial = new CreateTransactionRequest("PaymentIn", null, 10m, party.Id, cash.Id);
        var entry = (await _store.AddTransactionAsync(company, initial, _userId, true)).Value!;
        var update = new UpdateTransactionRequest(entry.Date, 12m, party.Id, cash.Id, "  paid  ", " ", CheckForDuplicates: true);
        var result = await _store.UpdateTransactionAsync(company, entry.Id, update, _userId, true);
        Assert.True(result.Ok, result.Error);
        await using var db = _dbFactory.CreateDbContext();
        var item = await db.Outbox.SingleAsync();
        Assert.Equal("Create", item.Operation);
        Assert.Equal(initial with { Id = entry.Id, Date = entry.Date, Amount = 12m, Remarks = "paid" },
            JsonSerializer.Deserialize<CreateTransactionRequest>(item.PayloadJson, LocalBooksStore.SyncJson));
    }

    [Fact]
    public async Task Offline_attachments_save_read_and_build_migration_bundles()
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Shop A"), _userId)).Value!.CompanyId;
        var cash = (await _store.GetMoneyAccountsAsync(companyId)).Value!.Single(a => a.Name == "Cash");
        var party = (await _store.AddPartyAsync(companyId, new SavePartyRequest("Sita", "Customer"), _userId, enqueueOutbox: false)).Value!;
        var today = CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);
        var txn = (await _store.AddTransactionAsync(companyId, new CreateTransactionRequest("PaymentIn", today, 250m, party.Id, cash.Id), _userId, enqueueOutbox: false)).Value!;

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var saved = await _store.SaveLocalAttachmentAsync(companyId, txn.Id, "bill.png", "image/png", png, _userId, pendingUpload: false);
        Assert.True(saved.Ok, saved.Error);

        var visible = await _store.GetPartyLedgerAsync(companyId, party.Id, AllPartyTypes, AllTxnTypes);
        var restricted = await _store.GetPartyLedgerAsync(companyId, party.Id, AllPartyTypes, new HashSet<TransactionType>());
        Assert.Equal(saved.Value!.Id, Assert.Single(Assert.Single(visible.Value!.Lines).Attachments).Id);
        Assert.Empty(Assert.Single(restricted.Value!.Lines).Attachments);
        Assert.Equal(visible.Value.ClosingBalance, restricted.Value.ClosingBalance);

        var read = await _store.TryReadLocalAttachmentFileAsync(companyId, saved.Value!.Id);
        Assert.NotNull(read);
        Assert.Equal(png, read!.Content);

        var bundles = await _store.BuildMigrationBundlesAsync();
        var bundle = Assert.Single(bundles);
        Assert.Equal(companyId, bundle.Snapshot.CompanyId);
        Assert.Single(bundle.Snapshot.Transactions);
        Assert.Single(bundle.Attachments);
        Assert.Equal(txn.Id, bundle.Attachments[0].TransactionId);
    }

    [Fact]
    public async Task Single_company_export_matches_the_upgrade_snapshot_and_excludes_other_books()
    {
        var first = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("First"), _userId)).Value!.CompanyId;
        var second = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Second"), _userId)).Value!.CompanyId;
        await _store.AddPartyAsync(first, new SavePartyRequest("Private customer", "Customer"), _userId, false);
        await _store.AddMoneyAccountAsync(second, new SaveMoneyAccountRequest("Current", "Bank", OpeningBalance: -23.55m), _userId, false);

        var exported = await _store.ExportCompanyBackupJsonAsync(second);
        Assert.True(exported.Ok, exported.Error);
        Assert.DoesNotContain("Private customer", exported.Value);
        var snapshot = (await _store.BuildMigrationBundlesAsync()).Single(b => b.Snapshot.CompanyId == second).Snapshot;
        Assert.Equal(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(LocalBooksStore.SyncJson) { WriteIndented = true }), exported.Value);
        Assert.Equal(404, (await _store.ExportCompanyBackupJsonAsync(Guid.CreateVersion7())).StatusCode);
    }

    [Fact]
    public async Task Portable_json_backup_and_restore_preserves_balances_with_new_ids()
    {
        var companyId = (await _store.CreateLocalCompanyAsync(new CreateCompanyRequest("Backup Biz"), _userId)).Value!.CompanyId;
        var cash = (await _store.GetMoneyAccountsAsync(companyId)).Value!.Single(a => a.Name == "Cash");
        var party = (await _store.AddPartyAsync(companyId, new SavePartyRequest("Gita", "Customer", OpeningBalance: 500m, OpeningSide: "ToReceive"), _userId, enqueueOutbox: false)).Value!;
        var today = CompanyClock.Today(CompanyClock.DefaultTimeZoneId, TimeProvider.System);
        Assert.True((await _store.AddTransactionAsync(companyId, new CreateTransactionRequest("PaymentIn", today, 200m, party.Id, cash.Id), _userId, enqueueOutbox: false)).Ok);

        var exported = await _store.ExportCompanyBackupJsonAsync(companyId);
        Assert.True(exported.Ok, exported.Error);

        var restored = await _store.ImportCompanyBackupJsonAsync(exported.Value!, _userId);
        Assert.True(restored.Ok, restored.Error);
        Assert.NotEqual(companyId, restored.Value!.CompanyId);

        var restoredParties = (await _store.GetPartiesAsync(restored.Value.CompanyId, AllPartyTypes)).Value!;
        var restoredParty = Assert.Single(restoredParties);
        Assert.Equal("Gita", restoredParty.Name);
        Assert.Equal(300m, restoredParty.Balance);
    }
}
