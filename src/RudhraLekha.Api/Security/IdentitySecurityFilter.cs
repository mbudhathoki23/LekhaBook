using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.Data;

namespace RudhraLekha.Api.Security;

/// <summary>Protect authenticator management in addition to Identity's ordinary bearer authorization.</summary>
public sealed class IdentitySecurityFilter : IEndpointFilter
{
    /// <summary>
    /// The sign-in name may be an email or a phone number. Identity only knows emails, so a phone number is
    /// swapped for the email of the account that owns it. An unknown number is left as typed and fails like
    /// any wrong email, so the answer never says which of the two was wrong. Lockout and the rate limit
    /// still apply because Identity handles the rest of the request.
    /// </summary>
    private static async Task ResolvePhoneSignInAsync(EndpointFilterInvocationContext context)
    {
        var index = -1;
        for (var i = 0; i < context.Arguments.Count; i++)
        {
            if (context.Arguments[i] is LoginRequest)
            {
                index = i;
                break;
            }
        }

        if (index < 0 || context.Arguments[index] is not LoginRequest login
            || PhoneNumbers.LooksLikeEmail(login.Email) || PhoneNumbers.Normalize(login.Email) is not { } phone)
        {
            return;
        }

        var auth = context.HttpContext.RequestServices.GetRequiredService<AuthDbContext>();
        var email = await auth.Users.AsNoTracking()
            .Where(u => u.PhoneNumber == phone && u.Email != null)
            .Select(u => u.Email)
            .FirstOrDefaultAsync(context.HttpContext.RequestAborted);
        if (email is null)
        {
            return;
        }

        context.Arguments[index] = new LoginRequest
        {
            Email = email,
            Password = login.Password,
            TwoFactorCode = login.TwoFactorCode,
            TwoFactorRecoveryCode = login.TwoFactorRecoveryCode,
        };
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        await ResolvePhoneSignInAsync(context);
        var change = context.Arguments.OfType<TwoFactorRequest>().SingleOrDefault();
        if (change is null)
        {
            return await next(context);
        }

        var users = context.HttpContext.RequestServices.GetRequiredService<UserManager<AppUser>>();
        var user = await users.GetUserAsync(context.HttpContext.User);
        if (user is null) return await next(context);

        var enabled = await users.GetTwoFactorEnabledAsync(user);
        var destructive = change.Enable == false || change.ResetRecoveryCodes || change.ResetSharedKey;
        if (enabled && destructive)
        {
            if (await users.IsLockedOutAsync(user))
            {
                return Results.Problem("Too many verification attempts. Please try again later.", statusCode: 429);
            }

            var proof = (change.TwoFactorCode ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal);
            var verified = proof.Length > 0 && await users.VerifyTwoFactorTokenAsync(
                user, users.Options.Tokens.AuthenticatorTokenProvider, proof.Replace("-", string.Empty, StringComparison.Ordinal));
            if (!verified && proof.Length > 0)
            {
                verified = (await users.RedeemTwoFactorRecoveryCodeAsync(user, proof)).Succeeded;
            }

            if (!verified)
            {
                await users.AccessFailedAsync(user);
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["TwoFactorCode"] = ["Enter a valid authenticator code or an unused recovery code."],
                });
            }

            await users.ResetAccessFailedCountAsync(user);
        }

        var result = await next(context);
        var response = result;
        while (response is INestedHttpResult nested) response = nested.Result;
        // A stolen access token must not be enough to retrieve an already enrolled TOTP secret.
        if (response is IValueHttpResult<TwoFactorResponse> { Value: { IsTwoFactorEnabled: true } state })
        {
            return TypedResults.Ok(new TwoFactorResponse
            {
                SharedKey = string.Empty,
                RecoveryCodes = state.RecoveryCodes,
                RecoveryCodesLeft = state.RecoveryCodesLeft,
                IsTwoFactorEnabled = true,
                IsMachineRemembered = state.IsMachineRemembered,
            });
        }
        return result;
    }
}
