using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

public sealed partial class LocalBooksStore
{
    public async Task<LocalDataSummary> GetSummaryAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return new LocalDataSummary(
            Companies: await db.Companies.CountAsync(c => !c.IsDeleted, ct),
            Parties: await db.Accounts.CountAsync(a => !a.IsDeleted && a.Type == AccountType.Party, ct),
            MoneyAccounts: await db.Accounts.CountAsync(a => !a.IsDeleted && (a.Type == AccountType.Cash || a.Type == AccountType.Bank || a.Type == AccountType.Cheque || a.Type == AccountType.Wallet), ct),
            Transactions: await db.Transactions.CountAsync(t => !t.IsDeleted && t.Status == TransactionStatus.Posted, ct),
            Attachments: await db.Attachments.CountAsync(a => !a.IsDeleted, ct));
    }

    public async Task<List<LocalCompanyMigrationBundle>> BuildMigrationBundlesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var read = await db.Database.BeginTransactionAsync(ct);
        var companies = await db.Companies.AsNoTracking().Where(c => !c.IsDeleted).OrderBy(c => c.CreatedAtUtc).ToListAsync(ct);
        var bundles = new List<LocalCompanyMigrationBundle>(companies.Count);

        foreach (var c in companies)
        {
            var snapshot = await ReadSnapshotAsync(db, c, ct);
            var receipts = await (
                from a in db.Attachments.AsNoTracking()
                where a.CompanyId == c.Id && !a.IsDeleted && (a.TransactionId != null || a.InvoiceId != null)
                join f in db.LocalAttachmentFiles on a.Id equals f.AttachmentId into files
                from file in files.DefaultIfEmpty()
                select new { a.Id, a.TransactionId, a.InvoiceId, a.FileName, a.ContentType, file.LocalPath }).ToListAsync(ct);

            var uploads = receipts.Where(a => _files.CanReadReceipt(db, c.Id, a.LocalPath))
                .Select(a => new LocalAttachmentToUpload(a.Id, a.TransactionId, a.InvoiceId, a.FileName, a.ContentType, a.LocalPath))
                .ToList();
            var logo = c.LogoStorageKey is { } key ? _files.LogoPath(db, c.Id, key) : null;
            if (!File.Exists(logo) || c.LogoContentType is null) logo = null;
            var logoMissing = c.LogoStorageKey is not null && logo is null;
            bundles.Add(new LocalCompanyMigrationBundle(snapshot, logo, c.LogoContentType, uploads)
            {
                MissingFiles = receipts.Count - uploads.Count + (logoMissing ? 1 : 0),
            });
        }

        await read.CommitAsync(ct);
        return bundles;
    }

    private static async Task<MigrateOfflineCompanyRequest> ReadSnapshotAsync(
        SqliteDbContext db, Company company, CancellationToken ct)
    {
        var cats = await db.PartyCategories.AsNoTracking().Where(x => x.CompanyId == company.Id).ToListAsync(ct);
        var accounts = await db.Accounts.AsNoTracking().Where(x => x.CompanyId == company.Id).ToListAsync(ct);
        var txns = await db.Transactions.AsNoTracking().Where(x => x.CompanyId == company.Id).ToListAsync(ct);
        var products = await db.Products.AsNoTracking().Where(x => x.CompanyId == company.Id).ToListAsync(ct);
        var invoices = await db.Invoices.AsNoTracking().Where(x => x.CompanyId == company.Id).ToListAsync(ct);
        return new MigrateOfflineCompanyRequest(
            CompanyId: company.Id,
            Name: company.Name,
            Phone: company.Phone,
            Address: company.Address,
            Pan: company.Pan,
            Calendar: company.Calendar.ToString(),
            FiscalYearStartMonth: company.FiscalYearStartMonth,
            Currency: company.Currency,
            TimeZoneId: company.TimeZoneId,
            PartyCategories: cats.Select(x => new MigratePartyCategoryDto(x.Id, x.Name, x.IsDeleted)).ToList(),
            Accounts: accounts.Select(a => new MigrateAccountDto(
                a.Id, a.Name, a.Type.ToString(), a.IsSystem, a.IsActive,
                a.OpeningBalance, a.OpeningSide.ToString(), a.OpeningAsOf,
                a.PartyType?.ToString(), a.Phone, a.Email, a.Address, a.Pan,
                a.PartyCategoryId, a.AccountHolderName, a.AccountNumber, a.IsDeleted, a.Role?.ToString())).ToList(),
            Transactions: txns.Select(t => new MigrateTransactionDto(
                t.Id, t.Type.ToString(), t.VoucherNo, t.IsManualNo, t.IsProvisionalNo,
                t.Date, t.Amount, t.FromAccountId, t.ToAccountId,
                t.Remarks, t.ChequeNo, t.ChequeDate, t.Status.ToString(), t.IsDeleted, t.InvoiceId)).ToList(),
            VatRegistered: company.VatRegistered,
            VatRate: company.VatRate,
            Products: products.Select(p => new MigrateProductDto(
                p.Id, p.Name, p.Unit, p.SaleRate, p.PurchaseRate, p.Taxable, p.IsActive, p.IsDeleted,
                p.TrackStock, p.OpeningQuantity, p.OpeningRate, p.OpeningAsOf)).ToList(),
            Invoices: invoices.Select(i => new MigrateInvoiceDto(
                InvoiceChanges.ToRequest(i), i.Number, i.FiscalYear, i.Sequence, i.PartyName, i.PartyAddress, i.PartyPan,
                i.TaxClaimable, i.Status.ToString(), i.IsDeleted, i.RegisteredTax)).ToList());
    }

    public async Task<LocalResult<string>> ExportCompanyBackupJsonAsync(Guid companyId, CancellationToken ct = default)
    {
        // A portable backup contains only the selected company's books, never the upload queue or file bytes.
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Metadata, accounts and transactions must all describe the same point in time.
        await using var read = await db.Database.BeginTransactionAsync(ct);
        var company = await db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted, ct);
        if (company is null)
        {
            return LocalResult<string>.NotFound("Company not found on this device.");
        }

        var snapshot = await ReadSnapshotAsync(db, company, ct);
        await read.CommitAsync(ct);
        var json = JsonSerializer.Serialize(snapshot, BackupJson);
        return LocalResult<string>.Success(json);
    }

    public async Task<LocalResult<CompanySummary>> ImportCompanyBackupJsonAsync(string json, Guid userId, CancellationToken ct = default)
    {
        MigrateOfflineCompanyRequest? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<MigrateOfflineCompanyRequest>(json, SyncJson);
        }
        catch (JsonException)
        {
            return LocalResult<CompanySummary>.BadRequest("That file is not a valid Rudhra Lekha backup.");
        }

        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Name))
        {
            return LocalResult<CompanySummary>.BadRequest("Backup file is missing company details.");
        }

        var (books, errors) = OfflineSnapshot.Read(snapshot, SnapshotPurpose.Restore, userId, UtcNow);
        return books is null
            ? LocalResult<CompanySummary>.BadRequest(JoinErrors(errors))
            : await SaveNewCompanyAsync(books, userId, ct);
    }
}
