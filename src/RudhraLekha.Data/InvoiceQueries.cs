using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Domain;

namespace RudhraLekha.Data;

/// <summary>What preparing a document did: the rows to stamp and save together, or why it was refused.</summary>
public sealed record InvoiceWrite(Invoice? Invoice, IReadOnlyList<SyncEntity> Changed, string? Field = null, string? Error = null)
{
    public bool Ok => Error is null;

    public static InvoiceWrite Refuse(string field, string error) => new(null, [], field, error);
}

/// <summary>
/// Reading and staging sales and purchase documents, the same way on the device and the server (D50–D55). Nothing
/// here saves: the caller stamps <see cref="InvoiceWrite.Changed"/> and commits it, under its own write lock.
/// </summary>
public static class InvoiceQueries
{
    public const string AlreadyConverted = "This proforma was already converted.";

    public static Task<Invoice?> FindInvoiceAsync(
        this RudhraLekhaDbContext db, Guid companyId, Guid id, CancellationToken ct = default) =>
        db.Invoices.SingleOrDefaultAsync(i => i.Id == id && i.CompanyId == companyId && !i.IsDeleted, ct);

    /// <summary>Documents without their lines, newest first, voided ones included.</summary>
    public static Task<List<Invoice>> InvoiceHeadersAsync(
        this RudhraLekhaDbContext db, Guid companyId, IReadOnlyCollection<InvoiceKind> kinds, CancellationToken ct = default)
    {
        var wanted = kinds.ToArray();
        return db.Invoices.AsNoTracking().IgnoreAutoIncludes()
            .Where(i => i.CompanyId == companyId && !i.IsDeleted && wanted.Contains(i.Kind))
            .OrderByDescending(i => i.Date).ThenByDescending(i => i.CreatedAtUtc)
            .ToListAsync(ct);
    }

    public static Task<List<Product>> ProductsAsync(this RudhraLekhaDbContext db, Guid companyId, CancellationToken ct = default) =>
        db.Products.AsNoTracking().Where(p => p.CompanyId == companyId && !p.IsDeleted).OrderBy(p => p.Name).ThenBy(p => p.Id).ToListAsync(ct);

    /// <summary>The live document made from each converted proforma, or only from <paramref name="proforma"/>.</summary>
    public static async Task<Dictionary<Guid, (Guid Id, string? Number)>> ConversionsAsync(
        this RudhraLekhaDbContext db, Guid companyId, Guid? proforma = null, CancellationToken ct = default)
    {
        var rows = await db.Invoices.AsNoTracking().IgnoreAutoIncludes()
            .Where(i => i.CompanyId == companyId && !i.IsDeleted && i.Status == TransactionStatus.Posted
                && i.SourceInvoiceId != null && (proforma == null || i.SourceInvoiceId == proforma))
            .OrderBy(i => i.CreatedAtUtc)
            .Select(i => new { Source = i.SourceInvoiceId!.Value, i.Id, i.Number })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.Source).ToDictionary(g => g.Key, g => (g.First().Id, g.First().Number));
    }

    /// <summary>
    /// Stages a new document (<paramref name="existing"/> null) or an edit, with its entries. <paramref name="assignNumber"/>
    /// is false on a device whose server hands out the numbers.
    /// </summary>
    public static async Task<InvoiceWrite> StageInvoiceAsync(
        this RudhraLekhaDbContext db, Company company, Invoice draft, Invoice? existing, DateOnly today, bool assignNumber,
        CancellationToken ct = default)
    {
        if (draft.Date == default) return InvoiceWrite.Refuse("date", "A date is required.");
        if (draft.Date > today) return InvoiceWrite.Refuse("date", "The date can't be in the future.");

        var party = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(
            a => a.Id == draft.PartyId && a.CompanyId == company.Id && !a.IsDeleted && a.Type == AccountType.Party, ct);
        if (party is null) return InvoiceWrite.Refuse("partyId", "That party doesn't exist.");

        var chargesVat = draft.Lines.Any(l => l.Taxable && l.TaxRate > 0);
        if (draft.Kind.IsSale() && chargesVat && !company.VatRegistered)
        {
            // A sale made while registered can still be corrected, but it can't be used to charge more VAT (D52).
            if (existing is not { TaxCeiling: > 0 and var ceiling })
            {
                return InvoiceWrite.Refuse("tax", "This business isn't VAT registered, so it can't charge VAT on a sale.");
            }

            if (draft.TaxAmount > ceiling)
            {
                return InvoiceWrite.Refuse("tax", "This business is no longer VAT registered, so the VAT on this sale can't be more than "
                    + ceiling.ToString("0.00", CultureInfo.InvariantCulture) + ".");
            }
        }

        if (await CheckSourceAsync(db, company.Id, draft, existing, ct) is { } refused) return refused;

        await db.DropUnknownProductsAsync(company.Id, draft, ct);

        if (draft.Kind.IsSale())
        {
            // Read before the edit replaces the amounts.
            draft.RegisteredTax = company.VatRegistered ? draft.TaxAmount : existing is { TaxCeiling: > 0 and var kept } ? kept : null;
        }

        int FiscalYear(DateOnly date) => FiscalYears.Of(date, company.Calendar, company.FiscalYearStartMonth);
        if (existing is not null)
        {
            if (existing.Number is not null && FiscalYear(existing.Date) != FiscalYear(draft.Date))
            {
                return InvoiceWrite.Refuse("date", "This document is numbered in its fiscal year. Choose a date in the same fiscal year.");
            }

            CopyEdit(db, existing, draft);
        }
        else
        {
            draft.TaxClaimable = draft.Kind.IsSale() || company.VatRegistered;
            db.Invoices.Add(draft);
        }

        var invoice = existing ?? draft;
        if (invoice.PartyName.Length == 0)
        {
            (invoice.PartyName, invoice.PartyAddress, invoice.PartyPan) = (party.Name, party.Address, party.Pan);
        }

        if (assignNumber && invoice.Number is null)
        {
            var year = FiscalYear(invoice.Date);
            var last = await db.Invoices.Where(i => i.CompanyId == company.Id && i.Kind == invoice.Kind && i.FiscalYear == year)
                .MaxAsync(i => i.Sequence, ct);
            SetNumber(invoice, year, (last ?? 0) + 1, company.FiscalYearStartMonth);
        }

        return await StageEntriesAsync(db, invoice, party, ct);
    }

    /// <summary>
    /// Clears links to products these books don't have; the line itself has everything it needs. Do this before comparing
    /// the document with a saved one, whose links were cleared when it was saved.
    /// </summary>
    public static async Task DropUnknownProductsAsync(this RudhraLekhaDbContext db, Guid companyId, Invoice draft, CancellationToken ct = default)
    {
        var productIds = draft.Lines.Where(l => l.ProductId != null).Select(l => l.ProductId!.Value).Distinct().ToArray();
        var known = productIds.Length == 0 ? [] : await db.Products
            .Where(p => p.CompanyId == companyId && productIds.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct);
        foreach (var line in draft.Lines.Where(l => l.ProductId is { } id && !known.Contains(id))) line.ProductId = null;
    }

    public static void SetNumber(Invoice invoice, int fiscalYear, int sequence, int startMonth)
    {
        invoice.FiscalYear = fiscalYear;
        invoice.Sequence = sequence;
        invoice.Number = InvoiceRules.FormatNumber(invoice.Kind, fiscalYear, startMonth, sequence);
    }

    /// <summary>Voids a document and its entries. The number stays used.</summary>
    public static async Task<InvoiceWrite> StageVoidAsync(this RudhraLekhaDbContext db, Invoice invoice, CancellationToken ct = default)
    {
        if (invoice.Kind.IsProforma() && (await db.ConversionsAsync(invoice.CompanyId, invoice.Id, ct)).Count > 0)
        {
            return InvoiceWrite.Refuse("status", AlreadyConverted);
        }

        invoice.Status = TransactionStatus.Void;
        var entries = await db.Transactions.Where(t => t.CompanyId == invoice.CompanyId && t.InvoiceId == invoice.Id
            && t.Status == TransactionStatus.Posted).ToListAsync(ct);
        foreach (var entry in entries) entry.Status = TransactionStatus.Void;
        return new(invoice, [invoice, .. entries]);
    }

    /// <summary>Replaces the lines of a tracked document in place, since a line is identified by its position.</summary>
    public static void ReplaceLines(this RudhraLekhaDbContext db, Invoice invoice, IEnumerable<InvoiceLine> lines)
    {
        var wanted = lines.OrderBy(l => l.LineNo).ToList();
        var have = invoice.Lines.ToDictionary(l => l.LineNo);
        foreach (var line in wanted)
        {
            line.InvoiceId = invoice.Id;
            if (have.Remove(line.LineNo, out var current)) db.Entry(current).CurrentValues.SetValues(line);
            else invoice.Lines.Add(line);
        }

        foreach (var extra in have.Values) invoice.Lines.Remove(extra);
    }

    private static async Task<InvoiceWrite?> CheckSourceAsync(
        RudhraLekhaDbContext db, Guid companyId, Invoice draft, Invoice? existing, CancellationToken ct)
    {
        if (existing is not null)
        {
            return existing.Kind.IsProforma() && (await db.ConversionsAsync(companyId, existing.Id, ct)).Count > 0
                ? InvoiceWrite.Refuse("status", AlreadyConverted)
                : null;
        }

        if (draft.SourceInvoiceId is not { } sourceId) return null;
        var source = await db.Invoices.AsNoTracking().IgnoreAutoIncludes()
            .SingleOrDefaultAsync(i => i.Id == sourceId && i.CompanyId == companyId && !i.IsDeleted, ct);
        if (source is null || !source.Kind.IsProforma() || !source.IsLive || source.Kind.Converted() != draft.Kind)
        {
            return InvoiceWrite.Refuse("sourceInvoiceId", "That proforma can't be converted.");
        }

        return (await db.ConversionsAsync(companyId, sourceId, ct)).Count > 0
            ? InvoiceWrite.Refuse("status", AlreadyConverted)
            : null;
    }

    private static void CopyEdit(RudhraLekhaDbContext db, Invoice current, Invoice draft)
    {
        if (current.PartyId != draft.PartyId) current.PartyName = string.Empty; // take the new party's details
        current.PartyId = draft.PartyId;
        current.Date = draft.Date;
        current.DueDate = draft.DueDate;
        current.SupplierBillNo = draft.SupplierBillNo;
        current.Remarks = draft.Remarks;
        current.DiscountType = draft.DiscountType;
        current.DiscountValue = draft.DiscountValue;
        current.Subtotal = draft.Subtotal;
        current.DiscountAmount = draft.DiscountAmount;
        current.TaxableAmount = draft.TaxableAmount;
        current.ExemptAmount = draft.ExemptAmount;
        current.TaxAmount = draft.TaxAmount;
        current.RegisteredTax = draft.RegisteredTax;
        current.Total = draft.Total;
        db.ReplaceLines(current, draft.Lines);
    }

    private static async Task<InvoiceWrite> StageEntriesAsync(
        RudhraLekhaDbContext db, Invoice invoice, Account party, CancellationToken ct)
    {
        var added = new List<SyncEntity>();
        var changed = new List<SyncEntity>();
        var saved = await db.Transactions.Where(t => t.CompanyId == invoice.CompanyId && t.InvoiceId == invoice.Id)
            .ToDictionaryAsync(t => t.Id, ct);
        foreach (var posting in InvoiceRules.PostingsOf(invoice))
        {
            var account = await RoleAccountAsync(db, invoice.CompanyId, posting.Account, added, ct);
            var id = InvoiceRules.EntryId(invoice.Id, posting.Type);
            if (!saved.Remove(id, out var entry))
            {
                entry = new Transaction { Id = id, CompanyId = invoice.CompanyId, InvoiceId = invoice.Id, VoucherNo = string.Empty };
                db.Transactions.Add(entry);
            }

            var (from, to) = invoice.Kind.IsSale() ? (account, party) : (party, account);
            entry.Type = posting.Type;
            entry.Status = TransactionStatus.Posted;
            entry.Date = invoice.Date;
            entry.Amount = posting.Amount;
            entry.FromAccountId = from.Id;
            entry.ToAccountId = to.Id;
            entry.Remarks = invoice.Remarks;
            entry.VoucherNo = invoice.Number ?? invoice.Id.ToString();
            entry.IsProvisionalNo = invoice.Number is null;
            if (PostingRules.Validate(entry, from, to) is { Count: > 0 } errors)
            {
                return InvoiceWrite.Refuse("total", string.Join(" ", errors));
            }

            changed.Add(entry);
        }

        foreach (var stale in saved.Values.Where(t => t.Status == TransactionStatus.Posted))
        {
            stale.Status = TransactionStatus.Void;
            changed.Add(stale);
        }

        return new(invoice, [.. added, invoice, .. changed]);
    }

    /// <summary>The company's Sales, Purchases or VAT account by its role, added the first time it is needed (D53).</summary>
    private static async Task<Account> RoleAccountAsync(
        RudhraLekhaDbContext db, Guid companyId, BookRole role, List<SyncEntity> added, CancellationToken ct)
    {
        var account = await db.Accounts.AsNoTracking()
            .Where(a => a.CompanyId == companyId && !a.IsDeleted && a.Role == role)
            .OrderByDescending(a => a.Version > 0).ThenBy(a => a.CreatedAtUtc).ThenBy(a => a.Id)
            .FirstOrDefaultAsync(ct);
        if (account is not null) return account;

        var nameTaken = await db.CategoryNameInUseAsync(companyId, InvoiceRules.TypeOf(role), InvoiceRules.NameOf(role), ct);
        account = InvoiceRules.NewAccount(companyId, role, nameTaken);
        // Ids are chosen by clients and shared by all companies, so somebody may hold this one. That must not stop the
        // company's documents for good; the account is found by its role from then on.
        var taken = account.Id;
        if (await db.Accounts.AnyAsync(a => a.Id == taken, ct)) account.Id = Guid.CreateVersion7();
        db.Accounts.Add(account);
        added.Add(account);
        return account;
    }
}
