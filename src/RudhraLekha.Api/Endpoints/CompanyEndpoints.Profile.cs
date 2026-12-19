using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

public static partial class CompanyEndpoints
{
    private const string PhoneTaken = "This phone number is already used by another account.";

    private static async Task<Results<Ok<MeResponse>, UnauthorizedHttpResult>> GetMe(
        HttpContext http, AuthDbContext auth, PostgresDbContext db, IConfiguration config, TimeProvider clock)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.FindAsync(userId) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        if (userId == DemoAccount.UserId)
        {
            return TypedResults.Ok(new MeResponse(user.Id, user.Email!, user.DisplayName, [], null));
        }

        var companies = await (
            from m in db.CompanyMembers
            join c in db.Companies on m.CompanyId equals c.Id
            where m.UserId == userId && m.Status == MemberStatus.Active && !c.IsDeleted
            orderby c.Name
            select new { m, c.Name, c.Calendar }).ToListAsync();

        var readOnly = await PlanReadOnly.DatesAsync(db, companies.Select(x => x.m).ToList(), config, clock);
        return TypedResults.Ok(new MeResponse(
            user.Id, user.Email!, user.DisplayName,
            companies.Select(x => Summary(x.m, x.Name, x.Calendar,
                readOnly.TryGetValue(x.m.CompanyId, out var date) ? date : null)).ToList(),
            user.PhoneNumber));
    }

    private static async Task<Results<NoContent, ValidationProblem, UnauthorizedHttpResult>> UpdateMe(
        UpdateMeRequest request, HttpContext http, AuthDbContext auth)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.FindAsync(userId) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        if (Invalid(request.DisplayName, 200, "displayName") is { } problem)
        {
            return problem;
        }

        if (request.Phone is not null && await ApplyPhoneAsync(auth, user, request.Phone) is { } phoneProblem)
        {
            return phoneProblem;
        }

        user.DisplayName = request.DisplayName.Trim();
        return await SaveUserAsync(auth, user);
    }

    private static async Task<Results<NoContent, ValidationProblem, UnauthorizedHttpResult>> UpdatePhone(
        UpdatePhoneRequest request, HttpContext http, AuthDbContext auth)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.FindAsync(userId) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        if (await ApplyPhoneAsync(auth, user, request.Phone ?? string.Empty) is { } problem)
        {
            return problem;
        }

        return await SaveUserAsync(auth, user);
    }

    /// <summary>Sets the sign-in phone number from what was typed: empty removes it; otherwise it must be a phone number no other account uses.</summary>
    private static async Task<ValidationProblem?> ApplyPhoneAsync(AuthDbContext auth, AppUser user, string typed)
    {
        if (typed.Trim().Length == 0)
        {
            user.PhoneNumber = null;
            return null;
        }

        if (PhoneNumbers.Normalize(typed) is not { } phone)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = ["Enter a valid phone number."] });
        }

        if (await auth.Users.AnyAsync(u => u.PhoneNumber == phone && u.Id != user.Id))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = [PhoneTaken] });
        }

        user.PhoneNumber = phone;
        return null;
    }

    private static async Task<Results<NoContent, ValidationProblem, UnauthorizedHttpResult>> SaveUserAsync(AuthDbContext auth, AppUser user)
    {
        try
        {
            await auth.SaveChangesAsync();
        }
        catch (DbUpdateException) when (user.PhoneNumber is not null)
        {
            // Another account took the number between the check and the save (unique index).
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = [PhoneTaken] });
        }

        return TypedResults.NoContent();
    }
}
