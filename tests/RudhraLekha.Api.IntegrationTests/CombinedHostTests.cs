extern alias WebHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.Api.Security;
using RudhraLekha.Contracts;
using RudhraLekha.Testing;
using WebApp = WebHost::RudhraLekha.Web.Components.App;

namespace RudhraLekha.Api.IntegrationTests;

public sealed class CombinedHostTests(CombinedHostTests.Database database) : IClassFixture<CombinedHostTests.Database>
{
    public sealed class Database : ApiFixture
    {
        public string ConnectionString { get; private set; } = null!;

        protected override void Configure(Dictionary<string, string?> settings) =>
            ConnectionString = settings["ConnectionStrings:LekhaBook"]!;
    }

    [PostgresFact]
    public async Task Same_host_renders_the_Web_and_serves_the_bearer_API_and_restricted_demo()
    {
        using var factory = new WebApplicationFactory<WebApp>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing").ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LekhaBook"] = database.ConnectionString,
                    ["DataProtection:KeysPath"] = "",
                    ["Api:Embedded"] = "true",
                })));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });

        Assert.Contains("<h1", await client.GetStringAsync("/signin"));
        Assert.Equal("ready", (await client.GetFromJsonAsync<Dictionary<string, string>>("/health/ready"))!["status"]);
        using var unauthorized = await client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Null(unauthorized.Headers.Location);
        Assert.False(unauthorized.Headers.Contains("Set-Cookie"));

        var password = "Demo-test-" + Guid.NewGuid().ToString("N");
        Assert.Equal(0, await DemoAccount.SeedAsync(factory.Services, password));
        Assert.Equal(0, await DemoAccount.SeedAsync(factory.Services, password));
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "admin@lekhabook.com", password });
        login.EnsureSuccessStatusCode();
        var tokens = (await login.Content.ReadFromJsonAsync<ApiFixture.TokenResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var profile = await client.GetFromJsonAsync<MeResponse>("/api/me");
        Assert.Equal("admin@lekhabook.com", profile!.Email);
        Assert.Empty(profile.Companies);
        using var company = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Demo write"));
        Assert.Equal(HttpStatusCode.Forbidden, company.StatusCode);
    }
}
