using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Data.Postgres;

namespace RudhraLekha.Api.Security;

/// <summary>The shared sign-in demo has no company or account management access.</summary>
public static class DemoAccount
{
    private const string Email = "admin@lekhabook.com";
    internal static readonly Guid UserId = new("5e49e48b-8e1a-4bf3-a6ac-30a509570466");

    public static async Task<int> SeedAsync(IServiceProvider services, string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("The demo account password is missing.");
            return 1;
        }

        try
        {
            await using var scope = services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var existing = await users.FindByEmailAsync(Email);
            if (existing is not null)
            {
                var books = scope.ServiceProvider.GetRequiredService<PostgresDbContext>();
                var identity = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
                if (existing.Id != UserId || existing.TwoFactorEnabled || existing.PhoneNumber is not null
                    || await identity.UserRoles.AnyAsync(role => role.UserId == UserId)
                    || await books.CompanyMembers.AnyAsync(member => member.UserId == UserId)
                    || !await users.CheckPasswordAsync(existing, password))
                {
                    Console.Error.WriteLine("The demo address is already in use or its account settings differ.");
                    return 1;
                }

                Console.WriteLine("The restricted demo account is already configured.");
                return 0;
            }

            var account = new AppUser { Id = UserId, Email = Email, UserName = Email, DisplayName = "LekhaBook Demo" };
            var result = await users.CreateAsync(account, password);
            if (!result.Succeeded)
            {
                Console.Error.WriteLine("Identity could not create the restricted demo account.");
                return 1;
            }

            Console.WriteLine("Created the restricted demo account.");
            return 0;
        }
        catch (Exception)
        {
            // Identity and database errors can contain user data.
            Console.Error.WriteLine("Demo account setup could not complete.");
            return 1;
        }
    }

    public static void UseDemoAccountRestrictions(this WebApplication app) =>
        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api") && CompanyAccess.UserId(http.User) == UserId
                && !IsDemoEndpoint(http.Request))
            {
                await Results.Problem("The shared demo account can only view its profile.", statusCode: 403)
                    .ExecuteAsync(http);
                return;
            }

            await next(http);
        });

    private static bool IsDemoEndpoint(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) &&
            (request.Path.Equals("/api/me", StringComparison.OrdinalIgnoreCase) ||
             request.Path.Equals("/api/auth/manage/info", StringComparison.OrdinalIgnoreCase))) ||
        (HttpMethods.IsPost(request.Method) && request.Path.Equals("/api/auth/refresh", StringComparison.OrdinalIgnoreCase));
}
