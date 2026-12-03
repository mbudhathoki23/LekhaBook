using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

public sealed class AccountSecurity(RudhraLekhaApi api) : IAccountSecurity
{
    public Task<ApiResult<TwoFactorState>> GetTwoFactorAsync() =>
        api.GetAsync<TwoFactorState>("/api/account/security/two-factor");

    public Task<ApiResult<TwoFactorState>> ConfigureTwoFactorAsync(TwoFactorChange change) =>
        api.SendAsync<TwoFactorState>(HttpMethod.Post, "/api/auth/manage/2fa", change);

    public Task<ApiResult<bool>> SetPhoneAsync(string phone) =>
        api.SendAsync<bool>(HttpMethod.Put, "/api/me/phone", new UpdatePhoneRequest(phone));
}
