namespace RudhraLekha.Contracts;

// Shapes exchanged between RudhraLekha.Api and its clients (MAUI app, web app).
// Roles and permissions travel as strings so clients don't depend on the domain assembly.

public sealed record MeResponse(Guid UserId, string Email, string? DisplayName, IReadOnlyList<CompanySummary> Companies, string? Phone = null);

/// <summary>Phone: null leaves the saved number as it is, an empty string removes it.</summary>
public sealed record UpdateMeRequest(string DisplayName, string? Phone = null);

/// <summary>Empty removes the sign-in phone number.</summary>
public sealed record UpdatePhoneRequest(string? Phone);

/// <summary><paramref name="Calendar"/> is "BS" (Nepali miti, the default when null) or "AD".</summary>
public sealed record CreateCompanyRequest(string Name, string? Phone = null, string? Address = null, string? Pan = null, string? Calendar = null);

/// <summary>
/// A company the current user can open, with their role and effective permissions in it.
/// <paramref name="Calendar"/> ("BS" or "AD") is how its dates are shown and typed; they are stored and sent as AD.
/// <paramref name="ReadOnlyFromUtc"/> is set when the plan covering this user's work has ended or is running out:
/// from then the business is view-only.
/// </summary>
public sealed record CompanySummary(
    Guid CompanyId, string Name, string Role, IReadOnlyList<string> Permissions, string Calendar = "BS",
    DateTime? ReadOnlyFromUtc = null)
{
    public bool IsReadOnly(DateTime nowUtc) => ReadOnlyFromUtc is { } from && from <= nowUtc;
}

public sealed record UpdateCalendarRequest(string Calendar);

public sealed record CompanyDetails(
    Guid CompanyId, string Name, string? Phone, string? Email, string? Address, string? Pan,
    string Calendar, string Currency, string TimeZoneId, int FiscalYearStartMonth, bool HasLogo = false,
    DateTime? ReadOnlyFromUtc = null, bool VatRegistered = false, decimal VatRate = 13);

public sealed record MemberDto(
    Guid MemberId, Guid UserId, string DisplayName, string Role, string Status,
    IReadOnlyList<string>? CustomPermissions, IReadOnlyList<string> EffectivePermissions, DateTime JoinedAtUtc);

/// <summary>Invite someone by email. <paramref name="CustomPermissions"/> null = use the role template.</summary>
public sealed record InviteRequest(string Email, string DisplayName, string Role, IReadOnlyList<string>? CustomPermissions = null);

/// <summary>
/// The token is shown once. In v1 the inviter passes it on (email delivery comes later);
/// the invitee accepts it while signed in with the invited email.
/// </summary>
public sealed record InviteResponse(Guid InvitationId, string Token, DateTime ExpiresAtUtc);

public sealed record InvitationDto(Guid InvitationId, string Email, string DisplayName, string Role, DateTime ExpiresAtUtc);

public sealed record AcceptInvitationRequest(string Token);

public sealed record UpdateMemberRequest(string Role, IReadOnlyList<string>? CustomPermissions = null);

// Offline-to-online cloud upgrade: uploads a local offline company snapshot atomically and idempotently.

public sealed record MigratePartyCategoryDto(Guid Id, string Name, bool IsDeleted = false);

public sealed record MigrateAccountDto(
    Guid Id,
    string Name,
    string Type,
    bool IsSystem,
    bool IsActive,
    decimal OpeningBalance,
    string OpeningSide,
    DateOnly? OpeningAsOf,
    string? PartyType,
    string? Phone,
    string? Email,
    string? Address,
    string? Pan,
    Guid? PartyCategoryId,
    string? AccountHolderName,
    string? AccountNumber,
    bool IsDeleted = false,
    string? Role = null);

public sealed record MigrateTransactionDto(
    Guid Id,
    string Type,
    string VoucherNo,
    bool IsManualNo,
    bool IsProvisionalNo,
    DateOnly Date,
    decimal Amount,
    Guid FromAccountId,
    Guid ToAccountId,
    string? Remarks,
    string? ChequeNo,
    DateOnly? ChequeDate,
    string Status,
    bool IsDeleted = false,
    Guid? InvoiceId = null);

public sealed record MigrateOfflineCompanyRequest(
    Guid CompanyId,
    string Name,
    string? Phone,
    string? Address,
    string? Pan,
    string Calendar,
    int FiscalYearStartMonth,
    string Currency,
    string TimeZoneId,
    IReadOnlyList<MigratePartyCategoryDto> PartyCategories,
    IReadOnlyList<MigrateAccountDto> Accounts,
    IReadOnlyList<MigrateTransactionDto> Transactions,
    // Optional, so a backup made before sales and purchases existed still restores.
    bool VatRegistered = false,
    decimal VatRate = 13,
    IReadOnlyList<MigrateProductDto>? Products = null,
    IReadOnlyList<MigrateInvoiceDto>? Invoices = null);

public sealed record MigrateOfflineCompanyResponse(
    CompanySummary Company,
    int AccountsMigrated,
    int TransactionsMigrated,
    bool AlreadyExisted);

/// <summary>Whether a phone number can be used for a new account (Valid: it is a phone number).</summary>
public sealed record PhoneAvailability(bool Valid, bool Available);
