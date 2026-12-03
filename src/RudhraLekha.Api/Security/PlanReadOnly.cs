using RudhraLekha.Api.Endpoints;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using Microsoft.EntityFrameworkCore;

namespace RudhraLekha.Api.Security;

/// <summary>Marks a write that stays open on a view-only business: it takes access away, or answers for itself.</summary>
public sealed class AllowedWhenReadOnly;

/// <summary>
/// <see cref="BillingCatalog.GraceDays"/> days after the plan covering a business ends, it can be read and exported
/// but not changed (D35). Nothing here applies while <c>Billing:EnforceLimits</c> is off.
/// A refusal is 402, never 403: devices take 403 to mean they were removed and wipe the business.
/// </summary>
public static class PlanReadOnly
{
    public static TBuilder AllowWhenReadOnly<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new AllowedWhenReadOnly());

    /// <summary>
    /// The date from which each membership is view-only, by company, for those that have one. The plan that counts
    /// is the business owner's.
    /// </summary>
    public static async Task<Dictionary<Guid, DateTime>> DatesAsync(
        PostgresDbContext db, IReadOnlyCollection<CompanyMember> members, IConfiguration config, TimeProvider clock)
    {
        var dates = new Dictionary<Guid, DateTime>();
        if (!BillingEndpoints.IsEnforcementEnabled(config) || members.Count == 0)
        {
            return dates;
        }

        var companyIds = members.Select(m => m.CompanyId).ToList();
        var owners = await db.CompanyMembers.AsNoTracking()
            .Where(m => companyIds.Contains(m.CompanyId) && m.Role == CompanyRole.Owner && m.Status == MemberStatus.Active)
            .Select(m => new { m.CompanyId, m.UserId })
            .ToListAsync();
        var plans = new Dictionary<Guid, Subscription>();
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var member in members)
        {
            if (owners.FirstOrDefault(o => o.CompanyId == member.CompanyId) is not { } owner)
            {
                continue;
            }

            if (!plans.TryGetValue(owner.UserId, out var plan))
            {
                plans[owner.UserId] = plan = await BillingEndpoints.GetOrCreateSubscriptionAsync(db, owner.UserId, clock);
            }

            if (BillingCatalog.ReadOnlyFrom(plan, member.Role == CompanyRole.Owner, now) is { } date)
            {
                dates[member.CompanyId] = date;
            }
        }

        return dates;
    }

    public static async Task<bool> IsReadOnlyAsync(
        PostgresDbContext db, CompanyMember member, IConfiguration config, TimeProvider clock) =>
        (await DatesAsync(db, [member], config, clock)).TryGetValue(member.CompanyId, out var date)
        && date <= clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// One gate for every write under <c>/api/companies/{companyId}</c>, so a new endpoint can't be left out.
    /// Goes after authorization: someone who is not a member never learns anything about the plan.
    /// </summary>
    public static void UsePlanReadOnly(this WebApplication app) => app.Use(async (HttpContext http, RequestDelegate next) =>
    {
        var method = http.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method)
            && http.GetEndpoint()?.Metadata.GetMetadata<AllowedWhenReadOnly>() is null
            && await http.RequestServices.GetRequiredService<CompanyAccess>().GetMemberAsync() is { IsActive: true } member
            && await IsReadOnlyAsync(
                http.RequestServices.GetRequiredService<PostgresDbContext>(), member,
                http.RequestServices.GetRequiredService<IConfiguration>(),
                http.RequestServices.GetRequiredService<TimeProvider>()))
        {
            await BillingEndpoints.PaymentRequired(BillingCatalog.ReadOnlyMessage).ExecuteAsync(http);
            return;
        }

        await next(http);
    });
}
