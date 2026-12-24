using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

/// <summary>Current user, companies, staff and invitations (AGENT_PLAN § 4, § 9).</summary>
public static partial class CompanyEndpoints
{
    public static void MapCompanyEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/me", GetMe);
        api.MapPut("/me", UpdateMe);
        api.MapPut("/me/phone", UpdatePhone);
        api.MapPost("/companies", CreateCompany);
        api.MapPost("/companies/migrate", MigrateOfflineCompany);
        api.MapPost("/invitations/accept", AcceptInvitation);

        // Everything under a company: members only, checked before the request body is read.
        var company = api.MapGroup("/companies/{companyId:guid}").RequireCompanyMember();
        company.MapGet("", GetCompany);
        company.MapPut("/calendar", UpdateCalendar).RequirePermission(Permission.SettingsBusiness);
        company.MapPut("/tax", UpdateTax).RequirePermission(Permission.SettingsBusiness);
        company.MapGet("/members", ListMembers).RequirePermission(Permission.StaffView);
        company.MapPut("/members/{memberId:guid}", UpdateMember).RequirePermission(Permission.StaffEdit);
        company.MapDelete("/members/{memberId:guid}", RevokeMember).RequirePermission(Permission.StaffDelete).AllowWhenReadOnly();
        company.MapGet("/invitations", ListInvitations).RequirePermission(Permission.StaffView);
        company.MapPost("/invitations", Invite).RequirePermission(Permission.StaffCreate);
        company.MapDelete("/invitations/{invitationId:guid}", CancelInvitation).RequirePermission(Permission.StaffCreate).AllowWhenReadOnly();

        // The logo is readable by every member; only business settings can change it.
        company.MapGet("/logo", GetLogo);
        company.MapPut("/logo", SetLogo).RequirePermission(Permission.SettingsBusiness);
        company.MapDelete("/logo", DeleteLogo).RequirePermission(Permission.SettingsBusiness);
    }

    // ---------------- Companies ----------------

    private static async Task<Results<Created<CompanySummary>, ValidationProblem, ProblemHttpResult, UnauthorizedHttpResult>> CreateCompany(
        CreateCompanyRequest request, HttpContext http, AuthDbContext auth, PostgresDbContext db, IConfiguration config, TimeProvider clock)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.FindAsync(userId) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        if (Invalid(request.Name, BookFieldLimits.Name, "name") is { } problem)
        {
            return problem;
        }

        if (MasterValidation.CompanyContactErrors(request.Phone, request.Address, request.Pan) is { Count: > 0 } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var calendar = CalendarMode.BS;
        if (request.Calendar is not null)
        {
            if (ParseCalendar(request.Calendar) is not { } chosen)
            {
                return CalendarProblem();
            }

            calendar = chosen;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var company = new Company
        {
            Name = request.Name.Trim(),
            Calendar = calendar,
            Phone = request.Phone?.Trim(),
            Address = request.Address?.Trim(),
            Pan = request.Pan?.Trim(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        var books = CompanyBooks.Create(company, userId);
        var owner = NewOwner(company, user);
        if (await SaveNewCompanyAsync(db, config, clock, books, owner) is { } blocked)
        {
            return blocked;
        }

        return TypedResults.Created($"/api/companies/{company.Id}", Summary(owner, company.Name, company.Calendar));
    }

    private static CompanyMember NewOwner(Company company, AppUser user) => new()
    {
        CompanyId = company.Id,
        UserId = user.Id,
        DisplayName = user.DisplayName ?? user.Email!,
        Role = CompanyRole.Owner,
        JoinedAtUtc = company.CreatedAtUtc,
        UpdatedAtUtc = company.CreatedAtUtc,
    };

    private static async Task<ProblemHttpResult?> SaveNewCompanyAsync(
        PostgresDbContext db, IConfiguration config, TimeProvider clock, CompanyBooks books, CompanyMember owner,
        AuditLog? migration = null)
    {
        var enforce = BillingEndpoints.IsEnforcementEnabled(config);
        if (enforce)
        {
            await BillingEndpoints.GetOrCreateSubscriptionAsync(db, owner.UserId, clock);
        }

        await using var tx = await db.Database.BeginTransactionAsync();
        if (enforce && await BillingEndpoints.CheckOneMoreCompanyAsync(db, owner.UserId, books.Company.CreatedAtUtc) is { } billingBlock)
        {
            return BillingEndpoints.PaymentRequired(billingBlock);
        }

        db.AddCompanyBooks(books);
        db.CompanyMembers.Add(owner);
        if (migration is not null) db.AuditLogs.Add(migration);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return null;
    }

    private static async Task<Results<Ok<CompanyDetails>, NotFound>> GetCompany(
        Guid companyId, CompanyAccess access, PostgresDbContext db, IConfiguration config, TimeProvider clock)
    {
        var c = await db.Companies.AsNoTracking().SingleOrDefaultAsync(x => x.Id == companyId && !x.IsDeleted);
        if (c is null)
        {
            return TypedResults.NotFound();
        }

        var readOnly = await PlanReadOnly.DatesAsync(db, [await access.RequireMemberAsync()], config, clock);
        return TypedResults.Ok(new CompanyDetails(
            c.Id, c.Name, c.Phone, c.Email, c.Address, c.Pan,
            c.Calendar.ToString(), c.Currency, c.TimeZoneId, c.FiscalYearStartMonth, HasLogo: c.LogoStorageKey != null,
            ReadOnlyFromUtc: readOnly.TryGetValue(companyId, out var date) ? date : null,
            VatRegistered: c.VatRegistered, VatRate: c.VatRate));
    }

    /// <summary>Changes only how dates are shown and typed; stored dates are AD either way.</summary>
    private static async Task<Results<NoContent, NotFound, ValidationProblem>> UpdateCalendar(
        Guid companyId, UpdateCalendarRequest request, PostgresDbContext db, TimeProvider clock)
    {
        if (ParseCalendar(request.Calendar) is not { } calendar)
        {
            return CalendarProblem();
        }

        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted);
        if (company is null)
        {
            return TypedResults.NotFound();
        }

        if (company.Calendar != calendar)
        {
            company.Calendar = calendar;
            company.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
        }

        return TypedResults.NoContent();
    }

    /// <summary>Applies to new documents only: a saved one keeps the VAT it was issued with (D50, D52).</summary>
    private static async Task<Results<NoContent, NotFound, ValidationProblem>> UpdateTax(
        Guid companyId, UpdateTaxRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        if (TaxSettings.Validate(request) is { Count: > 0 } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted);
        if (company is null)
        {
            return TypedResults.NotFound();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var before = System.Text.Json.JsonSerializer.Serialize(new UpdateTaxRequest(company.VatRegistered, company.VatRate, company.Pan));
        TaxSettings.Apply(company, request);
        company.UpdatedAtUtc = now;
        db.AuditLogs.Add(new AuditLog
        {
            CompanyId = companyId,
            EntityType = nameof(Company),
            EntityId = companyId,
            Action = "UpdateTax",
            BeforeJson = before,
            AfterJson = System.Text.Json.JsonSerializer.Serialize(new UpdateTaxRequest(company.VatRegistered, company.VatRate, company.Pan)),
            UserId = (await access.RequireMemberAsync()).UserId,
            AtUtc = now,
        });
        await db.SaveChangesAsync();
        return TypedResults.NoContent();
    }

    // ---------------- Logo ----------------

    private static async Task<Results<FileContentHttpResult, NotFound>> GetLogo(Guid companyId, PostgresDbContext db)
    {
        var company = await db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted);
        if (company?.LogoStorageKey is not { } key || company.LogoContentType is not { } contentType
            || FileStore.StoragePath(companyId, key) is not { } path || !File.Exists(path))
        {
            return TypedResults.NotFound();
        }

        return TypedResults.File(await File.ReadAllBytesAsync(path), contentType);
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem>> SetLogo(
        Guid companyId, HttpRequest request, PostgresDbContext db, TimeProvider clock)
    {
        if (!request.HasFormContentType)
        {
            return FileProblem("Expected multipart form data.");
        }

        var form = await request.ReadFormAsync();
        var file = FileStore.UploadedFile(form);
        if (file is null || file.Length == 0)
        {
            return FileProblem("A file is required.");
        }

        if (!UploadRules.IsLogoType(file.ContentType))
        {
            return FileProblem("Logo must be a JPEG, PNG or WebP image.");
        }

        if (file.Length > UploadRules.MaxLogoBytes)
        {
            return FileProblem("Logo too large. Maximum 2 MB.");
        }

        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted);
        if (company is null)
        {
            return TypedResults.NotFound();
        }

        var contentType = file.ContentType.ToLowerInvariant();
        var key = FileStore.NewKey(UploadRules.Extension(contentType));
        var previous = company.LogoStorageKey;
        company.LogoStorageKey = key;
        company.LogoContentType = contentType;
        company.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        await FileStore.SaveNewAsync(companyId, key, file, () => db.SaveChangesAsync(), static rows => rows > 0);

        FileStore.DeleteQuietly(companyId, previous);
        return TypedResults.NoContent();
    }

    private static async Task<Results<NoContent, NotFound>> DeleteLogo(Guid companyId, PostgresDbContext db, TimeProvider clock)
    {
        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId && !c.IsDeleted);
        if (company is null)
        {
            return TypedResults.NotFound();
        }

        if (company.LogoStorageKey is not { } previous)
        {
            return TypedResults.NoContent();
        }

        company.LogoStorageKey = null;
        company.LogoContentType = null;
        company.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        FileStore.DeleteQuietly(companyId, previous);
        return TypedResults.NoContent();
    }

    private static ValidationProblem FileProblem(string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [message] });

    // ---------------- Helpers ----------------

    private static CompanySummary Summary(CompanyMember m, string companyName, CalendarMode calendar, DateTime? readOnlyFrom = null) =>
        new(m.CompanyId, companyName, m.Role.ToString(), m.EffectivePermissions.Order(StringComparer.Ordinal).ToList(), calendar.ToString(),
            readOnlyFrom);

    private static CalendarMode? ParseCalendar(string? calendar) =>
        Enum.TryParse<CalendarMode>(calendar, ignoreCase: true, out var mode) && Enum.IsDefined(mode) ? mode : null;

    private static ValidationProblem CalendarProblem() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["calendar"] = ["Calendar must be BS or AD."] });

    private static ValidationProblem? Invalid(string? value, int maxLength, string field) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Length > maxLength
            ? TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [$"Required, at most {maxLength} characters."] })
            : null;
}
