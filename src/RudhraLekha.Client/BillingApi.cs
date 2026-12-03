using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

public sealed class BillingApi(RudhraLekhaApi api) : IBillingApi
{
    public Task<ApiResult<BillingStatusResponse>> GetStatusAsync() =>
        api.GetAsync<BillingStatusResponse>("/api/billing/status");

    public Task<ApiResult<StartCheckoutResponse>> StartCheckoutAsync(StartCheckoutRequest request) =>
        api.SendAsync<StartCheckoutResponse>(HttpMethod.Post, "/api/billing/checkout", request);

    public Task<ApiResult<VerifyPaymentResponse>> VerifyPaymentAsync(VerifyPaymentRequest request) =>
        api.SendAsync<VerifyPaymentResponse>(HttpMethod.Post, "/api/billing/verify", request);

    public Task<ApiResult<VerifyPaymentResponse>> CheckPaymentAsync(Guid paymentId) =>
        api.SendAsync<VerifyPaymentResponse>(HttpMethod.Post, $"/api/billing/payments/{paymentId}/check", null);
}
