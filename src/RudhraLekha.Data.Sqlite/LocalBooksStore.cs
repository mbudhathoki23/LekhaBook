using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

/// <summary>Outcome of a local SQLite operation, mirroring API semantics (status code + optional error / duplicate warning).</summary>
public sealed record LocalResult<T>(T? Value, string? Error, int StatusCode, DuplicateTransactionWarning? DuplicateWarning = null)
{
    public bool Ok => Error is null;

    public static LocalResult<T> Success(T value, int statusCode = 200) => new(value, null, statusCode);
    public static LocalResult<T> BadRequest(string error) => new(default, error, 400);
    public static LocalResult<T> Forbidden(string error) => new(default, error, 403);
    public static LocalResult<T> NotFound(string error = "Not found.") => new(default, error, 404);
    public static LocalResult<T> Conflict(string error) => new(default, error, 409);
    internal static LocalResult<T> UserChanged() => Conflict("The active user has changed.");
    public static LocalResult<T> Duplicate(DuplicateTransactionWarning warning) =>
        new(default, "Possible duplicate entry.", 409, warning);
}

public sealed record LocalSyncIssue(long Id, Guid CompanyId, string EntityType, Guid EntityId, string Operation, int Attempts, string Error, DateTime CreatedAtUtc);

public sealed record LocalDataSummary(int Companies, int Parties, int MoneyAccounts, int Transactions, int Attachments);

public sealed record LocalAttachmentToUpload(Guid AttachmentId, Guid? TransactionId, Guid? InvoiceId, string FileName, string ContentType, string LocalPath);

public sealed record LocalCompanyMigrationBundle(
    MigrateOfflineCompanyRequest Snapshot,
    string? LogoPath,
    string? LogoContentType,
    IReadOnlyList<LocalAttachmentToUpload> Attachments)
{
    /// <summary>Referenced files absent from this device. An upgrade cannot safely put these books away.</summary>
    public int MissingFiles { get; init; }
}

/// <summary>
/// Full offline-first SQLite books engine shared by MAUI and tests.
/// Supports both standalone Offline Local Mode (enqueueOutbox = false) and Online-Synced Mode
/// (enqueueOutbox = true, writing entities and outbox items atomically with smart outbox coalescing).
/// </summary>
public sealed partial class LocalBooksStore(
    IDbContextFactory<SqliteDbContext> dbFactory,
    string filesRoot,
    TimeProvider? clock = null)
{
    public static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();
    private static readonly JsonSerializerOptions BackupJson = new(SyncJson) { WriteIndented = true };

    private readonly DeviceFiles _files = new(filesRoot);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    private readonly SemaphoreSlim _queueGate = new(1, 1);

    /// <summary>
    /// Held while the upload queue and the rows it describes are read and rewritten: by every change made here,
    /// and by sync while it claims items, records their results and applies a download. Without it an edit can
    /// slip between the engine reading an item and removing it, and be lost.
    /// </summary>
    public async Task<IDisposable> LockQueueAsync(CancellationToken ct = default)
    {
        await _queueGate.WaitAsync(ct);
        return new Held(_queueGate);
    }

    private sealed class Held(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    // Operations with no author parameter bind a context before waiting. A later sign-in may have
    // opened another database by the time the queue is available.
    private bool IsCurrent(SqliteDbContext db) =>
        dbFactory is not UserDatabaseFactory users || db.OwnerId == users.UserId;

    // ---------------- Companies (Local Mode & cached metadata) ----------------

    public async Task<List<CompanySummary>> ListCompaniesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var companies = await db.Companies.AsNoTracking()
            .Where(c => !c.IsDeleted)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
        var perms = RoleTemplates.For(CompanyRole.Owner).Order(StringComparer.Ordinal).ToList();
        return companies.Select(c => new CompanySummary(c.Id, c.Name, CompanyRole.Owner.ToString(), perms, c.Calendar.ToString())).ToList();
    }

    public async Task<LocalResult<CompanySummary>> CreateLocalCompanyAsync(CreateCompanyRequest request, Guid userId, CancellationToken ct = default)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > BookFieldLimits.Name)
        {
            return LocalResult<CompanySummary>.BadRequest("Business name is required (at most 200 characters).");
        }

        if (MasterValidation.CompanyContactErrors(request.Phone, request.Address, request.Pan) is { Count: > 0 } errors)
        {
            return LocalResult<CompanySummary>.BadRequest(JoinErrors(errors));
        }

        var calendar = CalendarMode.BS;
        if (!string.IsNullOrWhiteSpace(request.Calendar))
        {
            if (!Enum.TryParse<CalendarMode>(request.Calendar, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                return LocalResult<CompanySummary>.BadRequest("Calendar must be BS or AD.");
            }

            calendar = parsed;
        }

        var now = UtcNow;
        var company = new Company
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            Phone = MasterValidation.Clean(request.Phone),
            Address = MasterValidation.Clean(request.Address),
            Pan = MasterValidation.Clean(request.Pan),
            Calendar = calendar,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        return await SaveNewCompanyAsync(CompanyBooks.Create(company, userId), userId, ct);
    }

    private async Task<LocalResult<CompanySummary>> SaveNewCompanyAsync(CompanyBooks books, Guid userId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!db.IsOwnedBy(userId)) return LocalResult<CompanySummary>.UserChanged();
        var company = books.Company;
        db.Companies.Add(company);
        db.PartyCategories.AddRange(books.Categories);
        db.Accounts.AddRange(books.Accounts);
        db.Products.AddRange(books.Products);
        db.Invoices.AddRange(books.Invoices);
        db.Transactions.AddRange(books.Transactions);
        await db.SaveChangesAsync(ct);

        var perms = RoleTemplates.For(CompanyRole.Owner).Order(StringComparer.Ordinal).ToList();
        return LocalResult<CompanySummary>.Success(new CompanySummary(company.Id, company.Name, CompanyRole.Owner.ToString(), perms, company.Calendar.ToString()), 201);
    }

    public async Task EnsureCompanyMetadataAsync(CompanyDetails details, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        using var held = await LockQueueAsync(ct);
        if (!IsCurrent(db)) return;

        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == details.CompanyId, ct);
        var cal = Enum.TryParse<CalendarMode>(details.Calendar, true, out var parsed) ? parsed : CalendarMode.BS;
        string? removedLogo = null;
        if (company is null)
        {
            db.Companies.Add(new Company
            {
                Id = details.CompanyId,
                Name = details.Name,
                Phone = details.Phone,
                Email = details.Email,
                Address = details.Address,
                Pan = details.Pan,
                Calendar = cal,
                Currency = details.Currency,
                TimeZoneId = details.TimeZoneId,
                FiscalYearStartMonth = details.FiscalYearStartMonth,
                VatRegistered = details.VatRegistered,
                VatRate = details.VatRate,
                CreatedAtUtc = UtcNow,
                UpdatedAtUtc = UtcNow,
            });
        }
        else
        {
            company.Name = details.Name;
            company.Phone = details.Phone;
            company.Email = details.Email;
            company.Address = details.Address;
            company.Pan = details.Pan;
            company.Calendar = cal;
            company.Currency = details.Currency;
            company.TimeZoneId = details.TimeZoneId;
            company.FiscalYearStartMonth = details.FiscalYearStartMonth;
            company.VatRegistered = details.VatRegistered;
            company.VatRate = details.VatRate;
            company.UpdatedAtUtc = UtcNow;
            if (!details.HasLogo)
            {
                removedLogo = company.LogoStorageKey;
                company.LogoStorageKey = null;
                company.LogoContentType = null;
            }
        }

        await db.SaveChangesAsync(ct);
        _files.DeleteLogo(db, details.CompanyId, removedLogo);
    }

    public async Task<LocalResult<CompanyDetails>> GetCompanyDetailsAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.Companies.AsNoTracking().SingleOrDefaultAsync(x => x.Id == companyId && !x.IsDeleted, ct);
        if (c is null)
        {
            return LocalResult<CompanyDetails>.NotFound();
        }

        return LocalResult<CompanyDetails>.Success(new CompanyDetails(
            c.Id, c.Name, c.Phone, c.Email, c.Address, c.Pan,
            c.Calendar.ToString(), c.Currency, c.TimeZoneId, c.FiscalYearStartMonth, HasLogo: c.LogoStorageKey != null,
            VatRegistered: c.VatRegistered, VatRate: c.VatRate));
    }

    public async Task<LocalResult<bool>> UpdateCalendarAsync(Guid companyId, string calendar, CancellationToken ct = default)
    {
        if (!Enum.TryParse<CalendarMode>(calendar, ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
        {
            return LocalResult<bool>.BadRequest("Calendar must be BS or AD.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        using var held = await LockQueueAsync(ct);
        if (!IsCurrent(db)) return LocalResult<bool>.UserChanged();

        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted, ct);
        if (company is null)
        {
            return LocalResult<bool>.NotFound();
        }

        company.Calendar = mode;
        company.UpdatedAtUtc = UtcNow;
        await db.SaveChangesAsync(ct);
        return LocalResult<bool>.Success(true, 204);
    }

    public async Task<LocalResult<bool>> UpdateTaxAsync(Guid companyId, UpdateTaxRequest request, CancellationToken ct = default)
    {
        if (TaxSettings.Validate(request) is { Count: > 0 } errors) return LocalResult<bool>.BadRequest(JoinErrors(errors));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        using var held = await LockQueueAsync(ct);
        if (!IsCurrent(db)) return LocalResult<bool>.UserChanged();
        if (await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted, ct) is not { } company)
        {
            return LocalResult<bool>.NotFound();
        }

        TaxSettings.Apply(company, request);
        company.UpdatedAtUtc = UtcNow;
        await db.SaveChangesAsync(ct);
        return LocalResult<bool>.Success(true, 204);
    }

    private static void StampCreated(SyncEntity row, DateTime now, Guid userId)
    {
        row.CreatedAtUtc = row.UpdatedAtUtc = now;
        row.CreatedBy = row.UpdatedBy = userId;
    }

    private async Task<DateOnly> CompanyTodayAsync(SqliteDbContext db, Guid companyId, CancellationToken ct)
    {
        var zone = await db.Companies.AsNoTracking()
            .Where(c => c.Id == companyId)
            .Select(c => c.TimeZoneId)
            .FirstOrDefaultAsync(ct) ?? CompanyClock.DefaultTimeZoneId;
        return CompanyClock.Today(zone, _clock);
    }

    private static async Task<LedgerDto> BuildLedgerDtoAsync(
        SqliteDbContext db, AccountLedger ledger, IReadOnlySet<TransactionType> visibleTxnTypes, CancellationToken ct)
    {
        var attachments = await db.GetLedgerAttachmentsAsync(ledger, ct);
        var lines = BookDtos.LedgerLines(ledger.Lines, ledger.OtherSide, attachments, visibleTxnTypes.Contains);
        return new(ledger.Account.Id, Balances.SignedOpening(ledger.Account), ledger.Account.OpeningAsOf, lines, ledger.ClosingBalance);
    }

    private static string JoinErrors(IReadOnlyDictionary<string, string[]> errors) =>
        string.Join(" ", errors.Values.SelectMany(v => v));
}
