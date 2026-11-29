using System.Text;
using System.Text.Json;
using LekhaBook.Domain;

namespace LekhaBook.Domain.Tests;

public sealed class BillingTests
{
    private static readonly DateTime Now = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void New_trial_is_active_for_14_days_and_expires_afterward()
    {
        var sub = BillingCatalog.CreateTrial(Guid.CreateVersion7(), Now);

        Assert.True(BillingCatalog.IsActive(sub, Now));
        Assert.Equal(14, BillingCatalog.DaysRemaining(sub, Now));
        Assert.Equal(SubscriptionStatus.Trialing, BillingCatalog.EffectiveStatus(sub, Now));

        var expiredAt = Now.AddDays(14);
        Assert.False(BillingCatalog.IsActive(sub, expiredAt));
        Assert.Equal(0, BillingCatalog.DaysRemaining(sub, expiredAt));
        Assert.Equal(SubscriptionStatus.Expired, BillingCatalog.EffectiveStatus(sub, expiredAt));
        Assert.NotNull(BillingCatalog.CheckCreateCompany(sub, 0, expiredAt));
    }

    [Fact]
    public void Renewing_the_same_plan_adds_its_days_after_the_current_period()
    {
        var sub = BillingCatalog.CreateTrial(Guid.CreateVersion7(), Now);
        BillingCatalog.ApplyPaidPlan(sub, BillingPlan.ProMonthly, PaymentProvider.ESewa, Now);
        Assert.Equal(Now.AddDays(30), sub.CurrentPeriodEndUtc); // unused trial days have no value

        BillingCatalog.ApplyPaidPlan(sub, BillingPlan.ProMonthly, PaymentProvider.Khalti, Now.AddDays(10));

        Assert.Equal(Now.AddDays(60), sub.CurrentPeriodEndUtc);
    }

    [Theory]
    // Monthly and yearly are one plan paid two ways: switching costs and gives nothing.
    [InlineData(BillingPlan.ProYearly, BillingPlan.ProMonthly, 365 + 30)]
    [InlineData(BillingPlan.ProMonthly, BillingPlan.ProYearly, 30 + 365)]
    [InlineData(BillingPlan.BusinessYearly, BillingPlan.BusinessMonthly, 365 + 30)]
    // Between plans the unused time is converted at the yearly list prices (Rs 2,499 and Rs 5,999).
    [InlineData(BillingPlan.ProYearly, BillingPlan.BusinessMonthly, 365 * 2499.0 / 5999 + 30)]
    [InlineData(BillingPlan.BusinessYearly, BillingPlan.ProMonthly, 365 * 5999.0 / 2499 + 30)]
    public void Changing_plan_keeps_the_unused_time_at_its_value(BillingPlan from, BillingPlan to, double days)
    {
        var sub = BillingCatalog.CreateTrial(Guid.CreateVersion7(), Now);
        BillingCatalog.ApplyPaidPlan(sub, from, PaymentProvider.ESewa, Now);

        BillingCatalog.ApplyPaidPlan(sub, to, PaymentProvider.ESewa, Now);

        Assert.Equal(to, sub.Plan);
        Assert.Equal(Now.AddDays(days), sub.CurrentPeriodEndUtc, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Switching_billing_cycle_first_does_not_raise_the_value_of_unused_time()
    {
        var direct = BillingCatalog.CreateTrial(Guid.CreateVersion7(), Now);
        BillingCatalog.ApplyPaidPlan(direct, BillingPlan.ProYearly, PaymentProvider.ESewa, Now);
        BillingCatalog.ApplyPaidPlan(direct, BillingPlan.BusinessMonthly, PaymentProvider.ESewa, Now);

        var detour = BillingCatalog.CreateTrial(Guid.CreateVersion7(), Now);
        BillingCatalog.ApplyPaidPlan(detour, BillingPlan.ProYearly, PaymentProvider.ESewa, Now);
        BillingCatalog.ApplyPaidPlan(detour, BillingPlan.ProMonthly, PaymentProvider.ESewa, Now);
        BillingCatalog.ApplyPaidPlan(detour, BillingPlan.BusinessMonthly, PaymentProvider.ESewa, Now);

        // The detour bought 30 more days of Pro, which are worth 30 * 2499 / 5999 days of Business.
        Assert.Equal(direct.CurrentPeriodEndUtc.AddDays(30 * 2499.0 / 5999), detour.CurrentPeriodEndUtc, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void An_esewa_callback_must_sign_exactly_the_documented_fields()
    {
        const string secret = "test-secret";
        const string names = "total_amount,transaction_uuid,product_code";
        var signature = PaymentSignatures.ComputeHmacSha256Base64("total_amount=299,transaction_uuid=LB-1,product_code=EPAYTEST", secret);
        var payload = JsonSerializer.Serialize(new
        {
            status = "COMPLETE",
            total_amount = "299",
            transaction_uuid = "LB-1",
            product_code = "EPAYTEST",
            signed_field_names = names,
            signature,
        });

        var decoded = PaymentSignatures.ParseAndVerifyESewaCallback(Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)), secret);

        Assert.False(decoded!.SignatureValid);
    }

    [Fact]
    public void Pro_plan_blocks_staff_invites_and_enforces_company_limit()
    {
        var sub = BillingCatalog.CreateTrial(Guid.CreateVersion7(), Now);
        BillingCatalog.ApplyPaidPlan(sub, BillingPlan.ProYearly, PaymentProvider.ESewa, Now);

        Assert.Null(BillingCatalog.CheckCreateCompany(sub, 2, Now));
        Assert.NotNull(BillingCatalog.CheckCreateCompany(sub, 3, Now));
        Assert.NotNull(BillingCatalog.CheckInviteStaff(sub, 1, Now));
    }

    [Fact]
    public void Esewa_v2_hmac_signature_verifies_valid_callback_and_rejects_tampering()
    {
        const string secret = "8gBm/:&EnhH.1/q";
        var fields = "transaction_code,status,total_amount,transaction_uuid,product_code,signed_field_names";
        var msg = $"transaction_code=0007ABC,status=COMPLETE,total_amount=2499,transaction_uuid=LB-20261127-1234,product_code=EPAYTEST,signed_field_names={fields}";
        var sig = PaymentSignatures.ComputeHmacSha256Base64(msg, secret);

        var payload = JsonSerializer.Serialize(new
        {
            transaction_code = "0007ABC",
            status = "COMPLETE",
            total_amount = "2499",
            transaction_uuid = "LB-20261127-1234",
            product_code = "EPAYTEST",
            signed_field_names = fields,
            signature = sig,
        });
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

        var decoded = PaymentSignatures.ParseAndVerifyESewaCallback(base64, secret);
        Assert.NotNull(decoded);
        Assert.True(decoded!.SignatureValid);
        Assert.Equal("LB-20261127-1234", decoded.TransactionUuid);

        // Tamper amount -> signature must fail!
        var tampered = payload.Replace("2499", "10");
        var tamperedDecoded = PaymentSignatures.ParseAndVerifyESewaCallback(Convert.ToBase64String(Encoding.UTF8.GetBytes(tampered)), secret);
        Assert.NotNull(tamperedDecoded);
        Assert.False(tamperedDecoded!.SignatureValid);
    }

    [Fact]
    public void Stripe_webhook_signature_verifies_fresh_payload_and_rejects_stale_or_tampered()
    {
        const string secret = "whsec_test_secret_123";
        const string body = "{\"type\":\"checkout.session.completed\"}";
        var ts = new DateTimeOffset(Now).ToUnixTimeSeconds();
        var v1 = PaymentSignatures.ComputeHmacSha256Hex($"{ts}.{body}", secret);
        var header = $"t={ts},v1={v1}";

        Assert.True(PaymentSignatures.VerifyStripeWebhookSignature(body, header, secret, Now));
        Assert.False(PaymentSignatures.VerifyStripeWebhookSignature(body + " ", header, secret, Now));
        Assert.False(PaymentSignatures.VerifyStripeWebhookSignature(body, header, secret, Now.AddMinutes(10)));
        Assert.False(PaymentSignatures.VerifyStripeWebhookSignature(body, $"t={long.MaxValue},v1={v1}", secret, Now));
    }
}
