using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace LekhaBook.Api.IntegrationTests;

/// <summary>Runs without a database: the connection string is a placeholder that is never opened.</summary>
public sealed class HealthEndpointTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Health_returns_200_Healthy()
    {
        using var client = factory
            .WithTestSettings(new()
            {
                ["ConnectionStrings:LekhaBook"] = "Host=localhost;Port=1;Database=unused;Username=unused",
                ["Database:MigrateOnStartup"] = "false",
            })
            .CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Swagger_ui_and_openapi_spec_are_served_in_development()
    {
        using var client = factory
            .WithTestSettings(new()
            {
                ["ConnectionStrings:LekhaBook"] = "Host=localhost;Port=1;Database=unused;Username=unused",
                ["Database:MigrateOnStartup"] = "false",
            })
            .CreateClient();

        var openApi = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApi.StatusCode);
        var spec = await openApi.Content.ReadAsStringAsync();
        Assert.Contains("Lekha Books API", spec);
        Assert.Contains("\"Bearer\"", spec);

        var swaggerUi = await client.GetAsync("/swagger/index.html");
        Assert.Equal(HttpStatusCode.OK, swaggerUi.StatusCode);
        var html = await swaggerUi.Content.ReadAsStringAsync();
        Assert.Contains("Lekha Books API — Swagger", html);

        var swaggerJs = await client.GetAsync("/swagger/index.js");
        Assert.Equal(HttpStatusCode.OK, swaggerJs.StatusCode);
        var js = await swaggerJs.Content.ReadAsStringAsync();
        Assert.Contains("/openapi/v1.json", js);
    }
}
