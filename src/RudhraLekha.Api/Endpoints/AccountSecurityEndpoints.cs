using System.Security.Claims;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace RudhraLekha.Api.Endpoints;

public static class AccountSecurityEndpoints
{
    public static void MapAccountSecurityEndpoints(this IEndpointRouteBuilder app)
    {
        // Sign-up asks before it creates the account, so a taken number does not leave a half-made one.
        // Rate limited like sign-in (Program.cs); the register endpoint already reveals taken emails.
        app.MapGet("/api/auth/phone-available", async (string? phone, AuthDbContext auth, CancellationToken ct) =>
        {
            if (PhoneNumbers.Normalize(phone) is not { } normalized)
            {
                return Results.Ok(new PhoneAvailability(false, false));
            }

            return Results.Ok(new PhoneAvailability(true, !await auth.Users.AnyAsync(u => u.PhoneNumber == normalized, ct)));
        }).AllowAnonymous().RequireRateLimiting("auth");

        app.MapGet("/api/account/security/two-factor", async (HttpContext http, UserManager<AppUser> users) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var user = await users.GetUserAsync(http.User);
            if (user is null) return Results.Unauthorized();
            // Reading account settings must not generate an authenticator key or rotate the security stamp.
            return Results.Ok(new TwoFactorState(string.Empty, await users.CountRecoveryCodesAsync(user), null,
                await users.GetTwoFactorEnabledAsync(user), false));
        }).RequireAuthorization();
    }
}
