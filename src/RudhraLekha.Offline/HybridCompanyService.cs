using RudhraLekha.Client;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Offline;

/// <summary>
/// Company management for MAUI: runs 100% locally in Offline Local Mode, and uses the API with local
/// SQLite metadata/logo caching in Online-Synced Mode so company headers and logos work offline too.
/// </summary>
public sealed class HybridCompanyService(
    LocalBooksStore store,
    CompanyApi remote,
    ISessionService session,
    IConnectivityService connectivity,
    ISyncService sync) : ICompanyApi
{
    private const string OnlineOnlyStaffMessage = "Staff and invitations require Online Cloud mode. Upgrade in Settings to add your team.";

    private Guid CurrentUserId => session.Me?.UserId ?? UserDatabaseFactory.LocalOfflineUserId;

    private static ApiResult<T> UserChanged<T>() => new(default, "The active user has changed.", 403);

    public async Task<ApiResult<CompanySummary>> CreateCompanyAsync(CreateCompanyRequest request)
    {
        if (session.IsLocalMode)
        {
            var local = await store.CreateLocalCompanyAsync(request, CurrentUserId);
            return local.ToApi();
        }

        var created = await remote.CreateCompanyAsync(request);
        if (created.Ok && created.Value is not null)
        {
            // Pull the newly created company's seeded accounts right away.
            _ = sync.SyncNowAsync();
        }
        return created;
    }

    public async Task<ApiResult<CompanyDetails>> GetCompanyAsync(Guid companyId)
    {
        var user = CurrentUserId;
        if (!session.IsLocalMode && connectivity.IsOnline)
        {
            var result = await remote.GetCompanyAsync(companyId);
            if (user != CurrentUserId) return UserChanged<CompanyDetails>();
            if (result.Ok && result.Value is { } details)
            {
                await store.EnsureCompanyMetadataAsync(details);
                return user == CurrentUserId ? result : UserChanged<CompanyDetails>();
            }

            // This GET only checks membership. A 403 on an edit can mean a missing grant instead.
            if (result.IsForbidden) await DeviceRules.RevokeCompanyAsync(store, session, user, companyId);
            if (!result.IsNetworkError && result.StatusCode < 500) return result;
        }

        if (!DeviceRules.IsMember(session, companyId)) return new(null, "You are not a member of this company.", 403);
        var cached = await store.GetCompanyDetailsAsync(companyId);
        return user == CurrentUserId ? cached.ToApi() : UserChanged<CompanyDetails>();
    }

    public async Task<ApiResult<bool>> UpdateCalendarAsync(Guid companyId, string calendar)
    {
        if (session.IsLocalMode)
        {
            var local = await store.UpdateCalendarAsync(companyId, calendar);
            return local.ToApi();
        }

        var user = CurrentUserId;
        var r = await remote.UpdateCalendarAsync(companyId, calendar);
        if (r.Ok && user == CurrentUserId)
        {
            await store.UpdateCalendarAsync(companyId, calendar);
        }
        return r;
    }

    public async Task<ApiResult<bool>> UpdateTaxAsync(Guid companyId, UpdateTaxRequest request)
    {
        if (session.IsLocalMode) return (await store.UpdateTaxAsync(companyId, request)).ToApi();

        var user = CurrentUserId;
        var result = await remote.UpdateTaxAsync(companyId, request);
        if (result.Ok && user == CurrentUserId) await store.UpdateTaxAsync(companyId, request);
        return result;
    }

    public async Task<ApiResult<AttachmentFile>> GetLogoAsync(Guid companyId)
    {
        if (!DeviceRules.IsMember(session, companyId)) return new(null, "You are not a member of this company.", 403);
        var user = CurrentUserId;
        var cached = await store.GetLocalLogoAsync(companyId);
        if (user != CurrentUserId) return UserChanged<AttachmentFile>();
        if (session.IsLocalMode || !connectivity.IsOnline) return cached.ToApi();

        // Logo changes do not have a sync version. Revalidate when online and keep the last good
        // bytes during a temporary outage. A confirmed removal must clear the offline copy too.
        var result = await remote.GetLogoAsync(companyId);
        if (user != CurrentUserId) return UserChanged<AttachmentFile>();
        if (result.IsForbidden)
        {
            await DeviceRules.RevokeCompanyAsync(store, session, user, companyId);
        }
        else if (result.StatusCode == 404 && cached.Ok)
        {
            await store.DeleteLocalLogoAsync(companyId);
        }
        else if (result.Ok && result.Value is { } file)
        {
            if (cached.Value is not { } old || old.ContentType != file.ContentType
                || !old.Content.AsSpan().SequenceEqual(file.Content))
            {
                await store.SaveLocalLogoAsync(companyId, file.Content, file.ContentType);
            }
        }
        else if (cached.Ok && (result.IsNetworkError || result.StatusCode >= 500))
        {
            return cached.ToApi();
        }

        return user == CurrentUserId ? result : UserChanged<AttachmentFile>();
    }

    public async Task<ApiResult<bool>> UploadLogoAsync(Guid companyId, Stream fileStream, string fileName, string contentType)
    {
        var user = CurrentUserId;
        var bytes = await DeviceUpload.ReadAsync(fileStream, UploadRules.MaxLogoBytes);
        if (bytes is null) return new(false, "Logo too large. Maximum 2 MB.", 413);
        if (user != CurrentUserId) return UserChanged<bool>();

        if (session.IsLocalMode)
        {
            var local = await store.SaveLocalLogoAsync(companyId, bytes, contentType);
            return local.ToApi();
        }

        using var uploadStream = new MemoryStream(bytes);
        var r = await remote.UploadLogoAsync(companyId, uploadStream, fileName, contentType);
        if (r.Ok && user == CurrentUserId)
        {
            await store.SaveLocalLogoAsync(companyId, bytes, contentType);
        }
        return r;
    }

    public async Task<ApiResult<bool>> DeleteLogoAsync(Guid companyId)
    {
        if (session.IsLocalMode)
        {
            var local = await store.DeleteLocalLogoAsync(companyId);
            return local.ToApi();
        }

        var user = CurrentUserId;
        var r = await remote.DeleteLogoAsync(companyId);
        if (r.Ok && user == CurrentUserId)
        {
            await store.DeleteLocalLogoAsync(companyId);
        }
        return r;
    }

    public Task<ApiResult<List<MemberDto>>> GetMembersAsync(Guid companyId) =>
        session.IsLocalMode
            ? Task.FromResult(new ApiResult<List<MemberDto>>(null, OnlineOnlyStaffMessage, 403))
            : remote.GetMembersAsync(companyId);

    public Task<ApiResult<MemberDto>> UpdateMemberAsync(Guid companyId, Guid memberId, UpdateMemberRequest request) =>
        session.IsLocalMode
            ? Task.FromResult(new ApiResult<MemberDto>(null, OnlineOnlyStaffMessage, 403))
            : remote.UpdateMemberAsync(companyId, memberId, request);

    public Task<ApiResult<bool>> RevokeMemberAsync(Guid companyId, Guid memberId) =>
        session.IsLocalMode
            ? Task.FromResult(new ApiResult<bool>(false, OnlineOnlyStaffMessage, 403))
            : remote.RevokeMemberAsync(companyId, memberId);

    public Task<ApiResult<List<InvitationDto>>> GetInvitationsAsync(Guid companyId) =>
        session.IsLocalMode
            ? Task.FromResult(new ApiResult<List<InvitationDto>>(null, OnlineOnlyStaffMessage, 403))
            : remote.GetInvitationsAsync(companyId);

    public Task<ApiResult<InviteResponse>> InviteAsync(Guid companyId, InviteRequest request) =>
        session.IsLocalMode
            ? Task.FromResult(new ApiResult<InviteResponse>(null, OnlineOnlyStaffMessage, 403))
            : remote.InviteAsync(companyId, request);

    public Task<ApiResult<bool>> CancelInvitationAsync(Guid companyId, Guid invitationId) =>
        session.IsLocalMode
            ? Task.FromResult(new ApiResult<bool>(false, OnlineOnlyStaffMessage, 403))
            : remote.CancelInvitationAsync(companyId, invitationId);

    public Task<ApiResult<CompanySummary>> AcceptInvitationAsync(string token) =>
        session.IsLocalMode
            ? Task.FromResult(new ApiResult<CompanySummary>(null, OnlineOnlyStaffMessage, 403))
            : remote.AcceptInvitationAsync(token);
}
