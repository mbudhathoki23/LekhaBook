using RudhraLekha.Contracts;

namespace RudhraLekha.UI.Services;

/// <summary>Online Cloud subscription status, checkout (eSewa / Khalti / Stripe), and payment verification.</summary>
public interface IBillingApi
{
    Task<ApiResult<BillingStatusResponse>> GetStatusAsync();

    Task<ApiResult<StartCheckoutResponse>> StartCheckoutAsync(StartCheckoutRequest request);

    Task<ApiResult<VerifyPaymentResponse>> VerifyPaymentAsync(VerifyPaymentRequest request);

    /// <summary>Asks the gateway again about an order of this user's that is still pending.</summary>
    Task<ApiResult<VerifyPaymentResponse>> CheckPaymentAsync(Guid paymentId);
}
