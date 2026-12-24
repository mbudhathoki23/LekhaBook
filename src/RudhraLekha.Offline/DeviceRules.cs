using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>
/// The server's permission rules, applied on the device before a change is saved, so that offline nobody is shown
/// something as saved that the server will refuse. The server still decides at upload. The user's rights are those
/// last received from it (D11); in offline-only mode the user owns the books.
/// <para>Each method returns why not, or null. Input that is merely invalid is left to the normal checks.</para>
/// </summary>
internal sealed class DeviceRules(ISessionService session, LocalBooksStore store, TimeProvider clock)
{
    private const string NotAMember = "You are not a member of this company.";

    private static readonly IReadOnlySet<PartyType> AllParties = Enum.GetValues<PartyType>().ToHashSet();

    private static readonly IReadOnlySet<TransactionType> AllTypes = Enum.GetValues<TransactionType>().ToHashSet();

    public static bool IsMember(ISessionService session, Guid companyId) =>
        session.IsLocalMode || session.Me?.Companies.Any(c => c.CompanyId == companyId) == true;

    /// <summary>Only a confirmed membership denial may discard unsent business records.</summary>
    public static async Task RevokeCompanyAsync(LocalBooksStore store, ISessionService session, Guid userId, Guid companyId)
    {
        try
        {
            await store.RevokeCompanyAsync(companyId, userId);
        }
        finally
        {
            // Even if the database is unavailable, offline reads must stop immediately.
            await session.ForgetCompanyAsync(userId, companyId);
        }
    }

    public IReadOnlySet<PartyType> VisiblePartyTypes(Guid companyId)
    {
        if (session.IsLocalMode) return AllParties;
        var grants = Member(companyId)?.EffectivePermissions;
        return AllParties.Where(type => grants?.Contains(MasterRules.PartyViewPermission(type)) == true).ToHashSet();
    }

    public IReadOnlySet<TransactionType> VisibleTransactionTypes(Guid companyId)
    {
        if (session.IsLocalMode) return AllTypes;
        var grants = Member(companyId)?.EffectivePermissions;
        return AllTypes.Where(type => grants?.Contains(EntryRules.ViewPermissionFor(type)) == true).ToHashSet();
    }

    public string? Has(Guid companyId, string permission, string denied) =>
        !Permission.AllowedWhenReadOnly(permission) && ViewOnly(companyId) is { } viewOnly ? viewOnly
        : Member(companyId) is not { } member ? NotAMember : member.Has(permission) ? null : denied;

    /// <summary>
    /// Why nothing can be changed here: the plan's grace period is over (D35). Asked first by every change, as the
    /// owner's role would otherwise allow it. The date is checked on the device, so it applies offline too.
    /// </summary>
    private string? ViewOnly(Guid companyId) =>
        !session.IsLocalMode
        && session.Me?.Companies.FirstOrDefault(c => c.CompanyId == companyId)?.IsReadOnly(clock.GetUtcNow().UtcDateTime) == true
            ? BillingCatalog.ReadOnlyMessage
            : null;

    // ---------------- Parties and money accounts ----------------

    public async Task<string?> AddPartyAsync(Guid companyId, SavePartyRequest request)
    {
        if (ViewOnly(companyId) is { } viewOnly)
        {
            return viewOnly;
        }

        if (Member(companyId) is not { } member)
        {
            return NotAMember;
        }

        if (MasterValidation.ParsePartyType(request.PartyType) is not { } type)
        {
            return null;
        }

        var today = await TodayAsync(companyId);
        return MasterRules.CheckCreateParty(member, type, request.OpeningBalance, request.OpeningAsOf ?? today, today);
    }

    public async Task<string?> EditPartyAsync(Guid companyId, Guid partyId, SavePartyRequest request)
    {
        if (ViewOnly(companyId) is { } viewOnly)
        {
            return viewOnly;
        }

        if (Member(companyId) is not { } member)
        {
            return NotAMember;
        }

        if (MasterValidation.ParsePartyType(request.PartyType) is not { } type
            || (await store.GetPartyAsync(companyId, partyId, AllParties)).Value is not { } party)
        {
            return null;
        }

        var today = await TodayAsync(companyId);
        var changed = party.OpeningBalance != request.OpeningBalance
            || !string.Equals(party.OpeningSide, request.OpeningSide, StringComparison.OrdinalIgnoreCase);
        var (asOf, openingChanged) = MasterRules.ResolveOpening(party.OpeningAsOf, request.OpeningAsOf, changed, today);
        return MasterRules.CheckEditParty(member, Enum.Parse<PartyType>(party.PartyType), type,
            openingChanged, request.OpeningBalance, asOf, today);
    }

    public async Task<string?> DeletePartyAsync(Guid companyId, Guid partyId) =>
        ViewOnly(companyId) is { } viewOnly ? viewOnly
        : Member(companyId) is not { } member ? NotAMember
        : (await store.GetPartyAsync(companyId, partyId, AllParties)).Value is { } party
            ? MasterRules.CheckDeleteParty(member, Enum.Parse<PartyType>(party.PartyType))
            : null;

    public async Task<string?> AddMoneyAccountAsync(Guid companyId, SaveMoneyAccountRequest request)
    {
        if (ViewOnly(companyId) is { } viewOnly)
        {
            return viewOnly;
        }

        if (Member(companyId) is not { } member)
        {
            return NotAMember;
        }

        if (!member.Has(Permission.AccountsAdd))
        {
            return "You don't have permission to add accounts.";
        }

        var today = await TodayAsync(companyId);
        return MasterRules.CheckMoneyAccountOpening(member, request.OpeningBalance, request.OpeningAsOf ?? today, today);
    }

    public async Task<string?> EditMoneyAccountAsync(Guid companyId, Guid accountId, SaveMoneyAccountRequest request)
    {
        if (ViewOnly(companyId) is { } viewOnly)
        {
            return viewOnly;
        }

        if (Member(companyId) is not { } member)
        {
            return NotAMember;
        }

        if (!member.Has(Permission.AccountsEdit))
        {
            return "You don't have permission to edit accounts.";
        }

        if ((await store.GetMoneyAccountAsync(companyId, accountId)).Value is not { } account)
        {
            return null;
        }

        var today = await TodayAsync(companyId);
        var changed = account.OpeningBalance != request.OpeningBalance;
        var (asOf, openingChanged) = MasterRules.ResolveOpening(account.OpeningAsOf, request.OpeningAsOf, changed, today);
        return openingChanged
            ? MasterRules.CheckMoneyAccountOpening(member, request.OpeningBalance, asOf, today)
            : null;
    }

    // ---------------- Entries ----------------

    public async Task<string?> AddEntryAsync(Guid companyId, TransactionType? type, DateOnly? date)
    {
        if (ViewOnly(companyId) is { } viewOnly)
        {
            return viewOnly;
        }

        if (Member(companyId) is not { } member)
        {
            return NotAMember;
        }

        if (type is not { } entryType)
        {
            return null;
        }

        var today = await TodayAsync(companyId);
        return EntryRules.CheckCreate(member, entryType, date ?? today, today);
    }

    public async Task<string?> ChangeEntryAsync(Guid companyId, Guid entryId, EntryAction action, DateOnly? newDate = null)
    {
        if (ViewOnly(companyId) is { } viewOnly)
        {
            return viewOnly;
        }

        if (Member(companyId) is not { } member)
        {
            return NotAMember;
        }

        if ((await store.GetTransactionAsync(companyId, entryId, AllTypes)).Value is not { } entry)
        {
            return null;
        }

        var existing = new Transaction
        {
            Id = entry.Id,
            CompanyId = companyId,
            VoucherNo = entry.VoucherNo,
            Type = Enum.Parse<TransactionType>(entry.Type),
            Date = entry.Date,
            CreatedBy = entry.CreatedBy,
            CreatedAtUtc = entry.CreatedAtUtc,
        };
        return EntryRules.CheckChange(member, existing, action, newDate, await TodayAsync(companyId), await ZoneAsync(companyId));
    }

    // ---------------- Sales and purchase documents ----------------

    public IReadOnlySet<InvoiceKind> VisibleInvoiceKinds(Guid companyId)
    {
        var member = Member(companyId);
        return Enum.GetValues<InvoiceKind>().Where(kind => member?.Has(InvoiceRules.ViewPermission(kind)) == true).ToHashSet();
    }

    public async Task<string?> AddInvoiceAsync(Guid companyId, SaveInvoiceRequest request) =>
        ViewOnly(companyId) is { } viewOnly ? viewOnly
        : Member(companyId) is not { } member ? NotAMember
        : InvoiceChanges.ParseKind(request.Kind) is { } kind
            ? InvoiceRules.CheckCreate(member, kind, request.Date, await TodayAsync(companyId))
            : null;

    public async Task<string?> ChangeInvoiceAsync(Guid companyId, Guid id, EntryAction action, DateOnly? newDate = null)
    {
        if (ViewOnly(companyId) is { } viewOnly) return viewOnly;
        if (Member(companyId) is not { } member) return NotAMember;
        if ((await store.GetInvoiceAsync(companyId, id, Enum.GetValues<InvoiceKind>())).Value?.Summary is not { } saved) return null;

        var existing = new Invoice
        {
            Id = id,
            CompanyId = companyId,
            Kind = Enum.Parse<InvoiceKind>(saved.Kind),
            PartyName = saved.PartyName,
            Date = saved.Date,
            CreatedBy = saved.CreatedBy,
            CreatedAtUtc = saved.CreatedAtUtc,
        };
        return InvoiceRules.CheckChange(member, existing, action, newDate, await TodayAsync(companyId), await ZoneAsync(companyId));
    }

    // ---------------- Helpers ----------------

    private CompanyMember? Member(Guid companyId)
    {
        var userId = session.Me?.UserId ?? UserDatabaseFactory.LocalOfflineUserId;
        if (session.IsLocalMode)
        {
            return new CompanyMember { CompanyId = companyId, UserId = userId, DisplayName = "Owner", Role = CompanyRole.Owner };
        }

        if (session.Me?.Companies.FirstOrDefault(c => c.CompanyId == companyId) is not { } company)
        {
            return null;
        }

        return new CompanyMember
        {
            CompanyId = companyId,
            UserId = userId,
            DisplayName = session.UserName ?? "",
            Role = Enum.TryParse<CompanyRole>(company.Role, out var role) ? role : CompanyRole.EntryPerson,
            CustomPermissions = [.. company.Permissions],
        };
    }

    private async Task<string> ZoneAsync(Guid companyId) =>
        (await store.GetCompanyDetailsAsync(companyId)).Value?.TimeZoneId is { Length: > 0 } zone
            ? zone
            : CompanyClock.DefaultTimeZoneId;

    private async Task<DateOnly> TodayAsync(Guid companyId) => CompanyClock.Today(await ZoneAsync(companyId), clock);
}
