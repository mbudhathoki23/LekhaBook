using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RudhraLekha.Domain;

/// <summary>Who may work with documents, what they post and how they are numbered (D53, D54, D57).</summary>
public static class InvoiceRules
{
    public static bool IsSale(this InvoiceKind kind) => kind is InvoiceKind.SalesInvoice or InvoiceKind.SalesProforma;

    public static bool IsProforma(this InvoiceKind kind) => kind is InvoiceKind.SalesProforma or InvoiceKind.PurchaseProforma;

    /// <summary>The document a proforma becomes.</summary>
    public static InvoiceKind Converted(this InvoiceKind kind) => kind.IsSale() ? InvoiceKind.SalesInvoice : InvoiceKind.PurchaseBill;

    /// <summary>Entries that belong to a document and can only change with it.</summary>
    public static bool IsInvoiceEntry(this TransactionType type) =>
        type is TransactionType.Sale or TransactionType.SaleTax or TransactionType.Purchase or TransactionType.PurchaseTax;

    // ---------------- Permissions ----------------

    public static string ViewPermission(InvoiceKind kind) => kind.IsSale() ? Permission.SalesView : Permission.PurchasesView;

    public static string PermissionFor(InvoiceKind kind, EntryAction action) => (kind.IsSale(), action) switch
    {
        (true, EntryAction.Create) => Permission.SalesCreate,
        (true, EntryAction.Edit) => Permission.SalesEdit,
        (true, EntryAction.Delete) => Permission.SalesDelete,
        (false, EntryAction.Create) => Permission.PurchasesCreate,
        (false, EntryAction.Edit) => Permission.PurchasesEdit,
        (false, EntryAction.Delete) => Permission.PurchasesDelete,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    public static string? CheckCreate(CompanyMember member, InvoiceKind kind, DateOnly date, DateOnly companyToday) =>
        EntryRules.CheckCreate(member, PermissionFor(kind, EntryAction.Create), Plural(kind), date, companyToday);

    public static string? CheckChange(
        CompanyMember member, Invoice existing, EntryAction action, DateOnly? newDate, DateOnly companyToday, string timeZoneId) =>
        EntryRules.CheckChange(member, PermissionFor(existing.Kind, action), Plural(existing.Kind),
            new(existing.CreatedBy, existing.CreatedAtUtc, existing.Date), action, newDate, companyToday, timeZoneId);

    private static string Plural(InvoiceKind kind) => kind switch
    {
        InvoiceKind.SalesInvoice => "sales invoices",
        InvoiceKind.PurchaseBill => "purchase bills",
        _ => "proformas",
    };

    // ---------------- Posting ----------------

    /// <summary>One entry a document should have.</summary>
    public readonly record struct Posting(TransactionType Type, BookRole Account, decimal Amount);

    /// <summary>The entries of a live document. None for a proforma. VAT that can't be claimed is part of the cost.</summary>
    public static IReadOnlyList<Posting> PostingsOf(Invoice invoice)
    {
        if (invoice.Kind.IsProforma()) return [];
        var sale = invoice.Kind.IsSale();
        var separateTax = invoice.TaxAmount > 0 && invoice.TaxClaimable;
        var net = new Posting(sale ? TransactionType.Sale : TransactionType.Purchase,
            sale ? BookRole.Sales : BookRole.Purchases, separateTax ? invoice.Total - invoice.TaxAmount : invoice.Total);
        return separateTax
            ? [net, new(sale ? TransactionType.SaleTax : TransactionType.PurchaseTax, BookRole.Vat, invoice.TaxAmount)]
            : [net];
    }

    /// <summary>The same id on every device and the server, so a downloaded entry replaces the local one.</summary>
    public static Guid EntryId(Guid invoiceId, TransactionType type) =>
        DerivedId.Create(invoiceId, type is TransactionType.SaleTax or TransactionType.PurchaseTax ? "tax" : "net");

    /// <summary>Every entry id a document can have.</summary>
    public static Guid[] EntryIds(Guid invoiceId) => [EntryId(invoiceId, TransactionType.Sale), EntryId(invoiceId, TransactionType.SaleTax)];

    public static Guid AccountId(Guid companyId, BookRole role) => DerivedId.Create(companyId, $"account:{role}");

    /// <summary>Ids kept for the built-in accounts, so a party or account can't take one before the first document.</summary>
    public static bool IsReservedAccountId(Guid companyId, Guid? id) => Enum.GetValues<BookRole>().Any(role => AccountId(companyId, role) == id);

    /// <summary>A new built-in account for <paramref name="role"/>. <paramref name="nameTaken"/> avoids a second category of the same name.</summary>
    public static Account NewAccount(Guid companyId, BookRole role, bool nameTaken) => new()
    {
        Id = AccountId(companyId, role),
        CompanyId = companyId,
        Name = nameTaken ? $"{NameOf(role)} (invoices)" : NameOf(role),
        Type = TypeOf(role),
        Role = role,
        IsSystem = true,
    };

    public static string NameOf(BookRole role) => role switch
    {
        BookRole.Sales => "Sales",
        BookRole.Purchases => "Purchases",
        _ => "VAT",
    };

    public static AccountType TypeOf(BookRole role) => role switch
    {
        BookRole.Sales => AccountType.Income,
        BookRole.Purchases => AccountType.Expense,
        _ => AccountType.Tax,
    };

    // ---------------- Numbers ----------------

    /// <summary>Far above any real count, and safe to add to.</summary>
    public const int MaxSequence = 999_999_999;

    /// <summary>The count at the end of a number, or null when it has none.</summary>
    public static int? SequenceOf(string number) =>
        int.TryParse(number.AsSpan(number.LastIndexOf('-') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
            && sequence is > 0 and <= MaxSequence ? sequence : null;

    public static string FormatNumber(InvoiceKind kind, int fiscalYear, int startMonth, int sequence)
    {
        var prefix = kind switch
        {
            InvoiceKind.SalesInvoice => "INV",
            InvoiceKind.PurchaseBill => "PB",
            InvoiceKind.SalesProforma => "PI",
            _ => "PP",
        };
        var year = startMonth == 1 ? $"{fiscalYear}" : $"{fiscalYear}/{(fiscalYear + 1) % 100:00}";
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}-{year}-{sequence:0000}");
    }
}

public static class FiscalYears
{
    /// <summary>
    /// The first calendar year of the fiscal year a date falls in, in the company's calendar. A date outside the
    /// Bikram Sambat table counts by AD, as it is shown (D20).
    /// </summary>
    public static int Of(DateOnly date, CalendarMode calendar, int startMonth)
    {
        var (year, month) = calendar == CalendarMode.BS && NepaliCalendar.TryFromAd(date, out var bs)
            ? (bs.Year, bs.Month)
            : (date.Year, date.Month);
        return month >= startMonth ? year : year - 1;
    }
}

/// <summary>An id worked out from another one (RFC 9562 version 8), so separate devices create the same row.</summary>
public static class DerivedId
{
    public static Guid Create(Guid source, string purpose)
    {
        var hash = SHA256.HashData([.. source.ToByteArray(bigEndian: true), .. Encoding.UTF8.GetBytes(purpose)]);
        var id = hash.AsSpan(0, 16);
        id[6] = (byte)((id[6] & 0x0F) | 0x80);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }
}
