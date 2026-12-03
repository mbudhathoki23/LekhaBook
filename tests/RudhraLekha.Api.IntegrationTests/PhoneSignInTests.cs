using System.Net;
using System.Net.Http.Json;
using RudhraLekha.Contracts;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

public sealed class PhoneSignInTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    private const string Password = "Passw0rd-123";

    private static string NewPhone() => "98" + Random.Shared.Next(10_000_000, 99_999_999);

    [PostgresFact]
    public async Task A_phone_number_signs_in_in_any_written_form()
    {
        var user = await api.NewUserAsync();
        var phone = NewPhone();
        (await user.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("Phone User", $"+977 {phone[..3]}-{phone[3..]}")))
            .EnsureSuccessStatusCode();

        using var anonymous = api.Factory.CreateClient(new() { HandleCookies = false });
        foreach (var name in new[] { phone, "+977" + phone, "00977" + phone, user.Email })
        {
            var login = await anonymous.PostAsJsonAsync("/api/auth/login", new { email = name, password = Password });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        var me = await user.Http.GetFromJsonAsync<MeResponse>("/api/me");
        Assert.Equal(phone, me!.Phone);
    }

    [PostgresFact]
    public async Task A_wrong_password_or_unknown_number_fails_the_same_way()
    {
        var user = await api.NewUserAsync();
        var phone = NewPhone();
        (await user.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("Phone User", phone))).EnsureSuccessStatusCode();

        using var anonymous = api.Factory.CreateClient(new() { HandleCookies = false });
        var wrongPassword = await anonymous.PostAsJsonAsync("/api/auth/login", new { email = phone, password = "wrong-Passw0rd" });
        var unknown = await anonymous.PostAsJsonAsync("/api/auth/login", new { email = NewPhone(), password = Password });

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    [PostgresFact]
    public async Task One_phone_number_belongs_to_one_account()
    {
        var first = await api.NewUserAsync();
        var second = await api.NewUserAsync();
        var phone = NewPhone();
        (await first.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("First", phone))).EnsureSuccessStatusCode();

        var taken = await second.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("Second", "+977" + phone));
        Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        Assert.Contains("already used", await taken.Content.ReadAsStringAsync());

        using var anonymous = api.Factory.CreateClient(new() { HandleCookies = false });
        var availability = await anonymous.GetFromJsonAsync<PhoneAvailability>($"/api/auth/phone-available?phone={phone}");
        Assert.Equal(new PhoneAvailability(true, false), availability);
        Assert.Equal(new PhoneAvailability(true, true),
            await anonymous.GetFromJsonAsync<PhoneAvailability>($"/api/auth/phone-available?phone={NewPhone()}"));
        Assert.Equal(new PhoneAvailability(false, false),
            await anonymous.GetFromJsonAsync<PhoneAvailability>("/api/auth/phone-available?phone=abc"));

        // Saving the same number again, or leaving it out, keeps it; an empty value removes it.
        (await first.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("First", phone))).EnsureSuccessStatusCode();
        (await first.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("First renamed"))).EnsureSuccessStatusCode();
        Assert.Equal(phone, (await first.Http.GetFromJsonAsync<MeResponse>("/api/me"))!.Phone);
        (await first.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("First", ""))).EnsureSuccessStatusCode();
        Assert.Null((await first.Http.GetFromJsonAsync<MeResponse>("/api/me"))!.Phone);
    }

    [PostgresFact]
    public async Task An_invalid_phone_number_is_rejected()
    {
        var user = await api.NewUserAsync();
        var response = await user.Http.PutAsJsonAsync("/api/me", new UpdateMeRequest("User", "not-a-phone"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [PostgresFact]
    public async Task A_signed_in_user_can_add_change_and_remove_their_phone_number()
    {
        var user = await api.NewUserAsync();
        var other = await api.NewUserAsync();
        var phone = NewPhone();
        (await other.Http.PutAsJsonAsync("/api/me/phone", new UpdatePhoneRequest(phone))).EnsureSuccessStatusCode();

        var taken = await user.Http.PutAsJsonAsync("/api/me/phone", new UpdatePhoneRequest("+977 " + phone));
        Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Http.PutAsJsonAsync("/api/me/phone", new UpdatePhoneRequest("abc"))).StatusCode);

        var mine = NewPhone();
        (await user.Http.PutAsJsonAsync("/api/me/phone", new UpdatePhoneRequest(mine))).EnsureSuccessStatusCode();
        var me = await user.Http.GetFromJsonAsync<MeResponse>("/api/me");
        Assert.Equal(mine, me!.Phone);
        Assert.NotNull(me.DisplayName); // the name is untouched

        using var anonymous = api.Factory.CreateClient(new() { HandleCookies = false });
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/api/auth/login", new { email = mine, password = Password })).StatusCode);

        (await user.Http.PutAsJsonAsync("/api/me/phone", new UpdatePhoneRequest(""))).EnsureSuccessStatusCode();
        Assert.Null((await user.Http.GetFromJsonAsync<MeResponse>("/api/me"))!.Phone);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/auth/login", new { email = mine, password = Password })).StatusCode);
    }

    [PostgresFact]
    public async Task Changing_the_phone_number_needs_a_signed_in_user()
    {
        using var anonymous = api.Factory.CreateClient(new() { HandleCookies = false });
        var response = await anonymous.PutAsJsonAsync("/api/me/phone", new UpdatePhoneRequest(NewPhone()));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
