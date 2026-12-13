using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using RudhraLekha.Api.Security;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

public static partial class CompanyEndpoints
{
    // ---------------- Members ----------------

    private static async Task<Ok<List<MemberDto>>> ListMembers(Guid companyId, PostgresDbContext db)
    {
        var members = await db.CompanyMembers.AsNoTracking()
            .Where(m => m.CompanyId == companyId)
            .OrderBy(m => m.Role).ThenBy(m => m.DisplayName)
            .ToListAsync();
        return TypedResults.Ok(members.Select(ToDto).ToList());
    }

    private static async Task<Results<Ok<MemberDto>, NotFound, ProblemHttpResult, ValidationProblem>> UpdateMember(
        Guid companyId, Guid memberId, UpdateMemberRequest request, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var actor = await access.RequireMemberAsync();
        var target = await db.CompanyMembers.SingleOrDefaultAsync(m => m.Id == memberId && m.CompanyId == companyId);
        if (target is null)
        {
            return TypedResults.NotFound();
        }

        if (ParseRole(request.Role) is not { } role)
        {
            return RoleProblem();
        }

        if ((StaffRules.CheckManage(actor, target, revoke: false)
             ?? StaffRules.CheckGrant(actor, role, request.CustomPermissions, isNewMember: false)) is { } denied)
        {
            return Forbidden(denied);
        }

        target.Role = role;
        target.CustomPermissions = request.CustomPermissions?.Distinct().ToList();
        target.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return TypedResults.Ok(ToDto(target));
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> RevokeMember(
        Guid companyId, Guid memberId, CompanyAccess access, PostgresDbContext db, TimeProvider clock)
    {
        var actor = await access.RequireMemberAsync();
        var target = await db.CompanyMembers.SingleOrDefaultAsync(m => m.Id == memberId && m.CompanyId == companyId);
        if (target is null)
        {
            return TypedResults.NotFound();
        }

        if (StaffRules.CheckManage(actor, target, revoke: true) is { } denied)
        {
            return Forbidden(denied);
        }

        // The revoked user's sync requests now get 403, and their device wipes this company (phase 8).
        target.Status = MemberStatus.Revoked;
        target.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return TypedResults.NoContent();
    }

    // ---------------- Invitations ----------------

    private static async Task<Ok<List<InvitationDto>>> ListInvitations(Guid companyId, PostgresDbContext db, TimeProvider clock)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var open = await db.Invitations.AsNoTracking()
            .Where(i => i.CompanyId == companyId && i.AcceptedAtUtc == null && i.CancelledAtUtc == null && i.ExpiresAtUtc > now)
            .OrderBy(i => i.CreatedAtUtc)
            .ToListAsync();
        return TypedResults.Ok(open.Select(i =>
            new InvitationDto(i.Id, i.NormalizedEmail.ToLowerInvariant(), i.DisplayName, i.Role.ToString(), i.ExpiresAtUtc)).ToList());
    }

    private static async Task<Results<Ok<InviteResponse>, ProblemHttpResult, ValidationProblem>> Invite(
        Guid companyId, InviteRequest request, CompanyAccess access, PostgresDbContext db, AuthDbContext auth, IConfiguration config, TimeProvider clock)
    {
        var actor = await access.RequireMemberAsync();

        if (BillingEndpoints.IsEnforcementEnabled(config))
        {
            var ownerUserId = await db.CompanyMembers.AsNoTracking()
                .Where(m => m.CompanyId == companyId && m.Role == CompanyRole.Owner && m.Status == MemberStatus.Active)
                .Select(m => (Guid?)m.UserId)
                .FirstOrDefaultAsync() ?? actor.UserId;
            var sub = await BillingEndpoints.GetOrCreateSubscriptionAsync(db, ownerUserId, clock);
            var activeCount = await db.CompanyMembers.CountAsync(m => m.CompanyId == companyId && m.Status == MemberStatus.Active);
            if (BillingCatalog.CheckInviteStaff(sub, activeCount, clock.GetUtcNow().UtcDateTime) is { } billingBlock)
            {
                // The owner's plan decides: sending anyone else to Billing would have them pay for nothing.
                return BillingEndpoints.PaymentRequired(ownerUserId == actor.UserId
                    ? billingBlock
                    : "This business's plan belongs to its owner. Ask the owner to renew or upgrade it in Billing.");
            }
        }

        if (Invalid(request.DisplayName, 200, "displayName") is { } nameProblem)
        {
            return nameProblem;
        }

        if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains('@') || request.Email.Length > 256)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["A valid email is required."] });
        }

        if (ParseRole(request.Role) is not { } role)
        {
            return RoleProblem();
        }

        if (StaffRules.CheckGrant(actor, role, request.CustomPermissions, isNewMember: true) is { } denied)
        {
            return Forbidden(denied);
        }

        var email = Invitation.NormalizeEmail(request.Email);
        var existingUserId = await auth.Users.Where(u => u.NormalizedEmail == email).Select(u => (Guid?)u.Id).SingleOrDefaultAsync();
        if (existingUserId is { } uid
            && await db.CompanyMembers.AnyAsync(m => m.CompanyId == companyId && m.UserId == uid && m.Status == MemberStatus.Active))
        {
            return TypedResults.Problem("That person is already a member of this company.", statusCode: StatusCodes.Status409Conflict);
        }

        var token = Base64UrlToken();
        var now = clock.GetUtcNow().UtcDateTime;
        var invitation = new Invitation
        {
            CompanyId = companyId,
            NormalizedEmail = email,
            DisplayName = request.DisplayName.Trim(),
            Role = role,
            CustomPermissions = request.CustomPermissions?.Distinct().ToList(),
            TokenHash = Hash(token),
            InvitedBy = actor.UserId,
            CreatedAtUtc = now,
            ExpiresAtUtc = now + Invitation.Lifetime,
        };
        db.Invitations.Add(invitation);
        await db.SaveChangesAsync();

        return TypedResults.Ok(new InviteResponse(invitation.Id, token, invitation.ExpiresAtUtc));
    }

    private static async Task<Results<NoContent, NotFound>> CancelInvitation(
        Guid companyId, Guid invitationId, PostgresDbContext db, TimeProvider clock)
    {
        var invitation = await db.Invitations.SingleOrDefaultAsync(i => i.Id == invitationId && i.CompanyId == companyId);
        if (invitation is null || invitation.AcceptedAtUtc is not null)
        {
            return TypedResults.NotFound();
        }

        invitation.CancelledAtUtc ??= clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<CompanySummary>, ProblemHttpResult, UnauthorizedHttpResult>> AcceptInvitation(
        AcceptInvitationRequest request, HttpContext http, AuthDbContext auth, PostgresDbContext db, IConfiguration config, TimeProvider clock)
    {
        if (CompanyAccess.UserId(http.User) is not { } userId || await auth.Users.FindAsync(userId) is not { } user)
        {
            return TypedResults.Unauthorized();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var hash = Hash(request.Token ?? string.Empty);
        var invitation = await db.Invitations.SingleOrDefaultAsync(i => i.TokenHash == hash);
        if (invitation is null || !invitation.IsOpen(now))
        {
            return TypedResults.Problem("This invitation is invalid, expired or already used.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (!string.Equals(user.NormalizedEmail, invitation.NormalizedEmail, StringComparison.Ordinal))
        {
            return Forbidden("This invitation was sent to a different email address.");
        }

        var member = await db.CompanyMembers.SingleOrDefaultAsync(m => m.CompanyId == invitation.CompanyId && m.UserId == userId);
        if (member is { IsActive: true })
        {
            return TypedResults.Problem("You are already a member of this company.", statusCode: StatusCodes.Status409Conflict);
        }

        Guid? billed = BillingEndpoints.IsEnforcementEnabled(config)
            ? await db.CompanyMembers.AsNoTracking()
                .Where(m => m.CompanyId == invitation.CompanyId && m.Role == CompanyRole.Owner && m.Status == MemberStatus.Active)
                .Select(m => (Guid?)m.UserId)
                .FirstOrDefaultAsync()
            : null;
        if (billed is { } existing)
        {
            await BillingEndpoints.GetOrCreateSubscriptionAsync(db, existing, clock);
        }

        // Invitations sent while there was room must not overfill the business: count again, under the owner's lock.
        await using var tx = await db.Database.BeginTransactionAsync();
        if (billed is { } ownerUserId)
        {
            var plan = await BillingEndpoints.LockSubscriptionAsync(db, ownerUserId, now);
            var members = await db.CompanyMembers.CountAsync(m => m.CompanyId == invitation.CompanyId && m.Status == MemberStatus.Active);
            if (BillingCatalog.CheckInviteStaff(plan, members, now) is not null)
            {
                // The person joining cannot fix it, so the reason is put in terms of the owner.
                return BillingEndpoints.PaymentRequired(BillingCatalog.IsActive(plan, now)
                    ? "This business has no room for another member on its current plan. Ask its owner to upgrade it in Billing."
                    : "This business's subscription has expired. Ask its owner to renew it in Billing.");
            }
        }

        if (member is null)
        {
            member = new CompanyMember { CompanyId = invitation.CompanyId, UserId = userId, DisplayName = invitation.DisplayName, JoinedAtUtc = now };
            db.CompanyMembers.Add(member);
        }

        // A previously revoked member comes back with the access in the new invitation.
        member.Role = invitation.Role;
        member.CustomPermissions = invitation.CustomPermissions;
        member.Status = MemberStatus.Active;
        member.DisplayName = invitation.DisplayName;
        member.UpdatedAtUtc = now;
        invitation.AcceptedAtUtc = now;
        invitation.AcceptedBy = userId;
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        var joined = await db.Companies.Where(c => c.Id == invitation.CompanyId).Select(c => new { c.Name, c.Calendar }).SingleAsync();
        return TypedResults.Ok(Summary(member, joined.Name, joined.Calendar));
    }

    private static MemberDto ToDto(CompanyMember m) =>
        new(m.Id, m.UserId, m.DisplayName, m.Role.ToString(), m.Status.ToString(), m.CustomPermissions,
            m.EffectivePermissions.Order(StringComparer.Ordinal).ToList(), m.JoinedAtUtc);

    private static CompanyRole? ParseRole(string? role) =>
        Enum.TryParse<CompanyRole>(role, ignoreCase: true, out var r) && Enum.IsDefined(r) ? r : null;

    private static ValidationProblem RoleProblem() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]>
        {
            ["role"] = [$"Role must be one of: {string.Join(", ", Enum.GetNames<CompanyRole>())}."],
        });

    private static ProblemHttpResult Forbidden(string detail) =>
        TypedResults.Problem(detail, statusCode: StatusCodes.Status403Forbidden);

    private static string Base64UrlToken() => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
}
