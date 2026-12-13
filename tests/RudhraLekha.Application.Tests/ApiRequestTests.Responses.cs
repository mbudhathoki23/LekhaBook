using System.Net;
using System.Net.Http.Json;
using RudhraLekha.Client;
using RudhraLekha.Contracts;

namespace RudhraLekha.Application.Tests;

public sealed partial class ApiRequestTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, "null")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.NoContent, "")]
    public async Task An_empty_success_cannot_stand_in_for_a_required_list(HttpStatusCode status, string json)
    {
        var client = Client(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) }));
        var result = await new ApiDataService(client).GetPartiesAsync(Guid.CreateVersion7());
        Assert.False(result.Ok);
        Assert.Null(result.Value);
        Assert.Equal(502, result.StatusCode);
    }

    [Fact]
    public async Task Empty_registration_and_delete_replies_are_valid()
    {
        var client = Client(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        Assert.True((await client.RegisterAsync("shop@example.test", "test")).Ok);
        Assert.True((await new CompanyApi(client).DeleteLogoAsync(Guid.CreateVersion7())).Ok);
    }

    [Fact]
    public async Task A_reply_for_another_company_cannot_be_used_as_cache_metadata()
    {
        var details = new CompanyDetails(Guid.CreateVersion7(), "Other", null, null, null, null, "BS", "NPR", "UTC", 1);
        var client = Client(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(details) }));

        var result = await new CompanyApi(client).GetCompanyAsync(Guid.CreateVersion7());

        Assert.Equal(502, result.StatusCode);
        Assert.Null(result.Value);
    }

    [Theory]
    [InlineData("image/png", 0)]
    [InlineData("image/jpeg", (int)UploadRules.MaxLogoBytes + 1)]
    [InlineData("application/pdf", 100)]
    [InlineData("text/html", 24)]
    public async Task Unexpected_logo_content_is_rejected_before_caching_or_rendering(string media, int size)
    {
        var client = Client(_ =>
        {
            var content = new ByteArrayContent(new byte[size]);
            content.Headers.ContentType = new(media);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var logo = await new CompanyApi(client).GetLogoAsync(Guid.CreateVersion7());

        Assert.Equal(502, logo.StatusCode);
        Assert.Null(logo.Value);
    }
}
