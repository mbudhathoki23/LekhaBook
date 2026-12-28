using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RudhraLekha.Testing;

namespace RudhraLekha.Api.IntegrationTests;

public sealed class SignUpErrorTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    [PostgresFact]
    public async Task A_repeated_email_is_called_an_email_and_not_a_username()
    {
        using var http = api.Factory.CreateClient();
        var account = new { email = $"twice-{Guid.NewGuid():N}@example.test", password = "same-email-1" };
        (await http.PostAsJsonAsync("/api/auth/register", account)).EnsureSuccessStatusCode();

        using var again = await http.PostAsJsonAsync("/api/auth/register", account);

        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        var errors = (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.All(errors.EnumerateObject().SelectMany(e => e.Value.EnumerateArray()),
            e => Assert.Equal("There is already an account with this email. Sign in instead.", e.GetString()));
    }
}
