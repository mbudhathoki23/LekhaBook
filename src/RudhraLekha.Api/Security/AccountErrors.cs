using Microsoft.AspNetCore.Identity;

namespace RudhraLekha.Api.Security;

/// <summary>The email is also the user name, so Identity reports a repeated one twice and calls it a "username".</summary>
public sealed class AccountErrors : IdentityErrorDescriber
{
    private const string EmailInUse = "There is already an account with this email. Sign in instead.";

    public override IdentityError DuplicateUserName(string userName) => new() { Code = nameof(DuplicateUserName), Description = EmailInUse };

    public override IdentityError DuplicateEmail(string email) => new() { Code = nameof(DuplicateEmail), Description = EmailInUse };
}
