extern alias WebHost;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.Contracts;
using WebHost::RudhraLekha.Web.Services;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Exercise the browser-facing routes with the real middleware and a controlled API response.</summary>
public sealed class PublicReportWebTests : IAsyncLifetime
{
    private const string Token = "test_link-123";
    private const string Link = "/r/" + Token;
    private const string File = "/files/997f02c2-5706-4585-a6d5-e8b148af53c9";
    private readonly ReportApi _api = new();
    private WebApplication _app = null!;
    private HttpClient _browser = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRazorComponents();
        builder.Services.AddLocalization();
        builder.Services.AddPublicReports();
        builder.Services.AddHttpClient("rudhralekha-api", c => c.BaseAddress = new Uri("https://api.test"))
            .ConfigurePrimaryHttpMessageHandler(() => _api);
        _app = builder.Build();
        _app.UseRouting();
        _app.UseRateLimiter();
        _app.MapPublicReports();
        await _app.StartAsync();
        _browser = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _browser.Dispose();
        await _app.DisposeAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("/csv")]
    [InlineData("/logo")]
    [InlineData(File)]
    public async Task A_missing_link_and_an_unavailable_api_are_distinct_on_every_route(string path)
    {
        _api.Reply = () => new(HttpStatusCode.NotFound);
        using var missing = await _browser.GetAsync(Link + path);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        AssertPrivate(missing);

        _api.Reply = () => new(HttpStatusCode.BadGateway);
        using var unavailable = await _browser.GetAsync(Link + path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        AssertPrivate(unavailable);
    }

    [Theory]
    [InlineData("/logo")]
    [InlineData(File)]
    public async Task An_interrupted_file_download_returns_a_retryable_status(string path)
    {
        _api.Reply = () => throw new HttpRequestException("Connection closed");
        using var response = await _browser.GetAsync(Link + path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        AssertPrivate(response);
    }

    [Theory]
    [InlineData("", "not-json")]
    [InlineData("/csv", "{")]
    [InlineData("/csv", "{}")]
    [InlineData("", "{\"lines\":[null]}")]
    public async Task An_invalid_statement_does_not_crash_rendering(string path, string json)
    {
        _api.Reply = () => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        using var response = await _browser.GetAsync(Link + path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        AssertPrivate(response);
    }

    [Fact]
    public async Task Invalid_tokens_never_reach_the_api()
    {
        foreach (var token in new[] { "invalid.link", new string('a', 101) })
        {
            using var response = await _browser.GetAsync($"/r/{token}/csv");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            AssertPrivate(response);
        }

        Assert.Equal(0, _api.Calls);
    }

    [Fact]
    public async Task Csv_keeps_unicode_signed_balances_and_spreadsheet_quoting()
    {
        var day = new DateOnly(2026, 12, 12);
        var report = new PublicReportDto("\u092A\u0938\u0932", null, null, null, false, "AD", "Shop, West", "Customer",
            null, null, null, null, null, day, day.AddDays(1), -10, null, -15,
            [new("PaymentIn", "7", day, 0, 5, -15, null, "=sum(A1)", null, [])]);
        _api.Reply = () => new(HttpStatusCode.OK) { Content = JsonContent.Create(report) };
        using var page = await _browser.GetAsync(Link);
        page.EnsureSuccessStatusCode();
        AssertPrivate(page);
        Assert.Contains("Shop, West", await page.Content.ReadAsStringAsync());

        using var response = await _browser.GetAsync(Link + "/csv");
        response.EnsureSuccessStatusCode();
        AssertPrivate(response);
        Assert.Equal("/api/public/report", _api.Path);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var csv = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"\u092A\u0938\u0932\",\"Shop, West\"", csv);
        Assert.Contains("\"'=sum(A1)\"", csv);
        Assert.Contains("\"-15.00\"", csv);
        Assert.Equal("statement-2026-12-12.csv", response.Content.Headers.ContentDisposition?.FileNameStar);
    }

    [Theory]
    [InlineData(File, "application/pdf", "receipt.pdf")]
    [InlineData("/logo", "image/png", null)]
    public async Task Allowed_files_keep_their_original_bytes_and_download_behavior(string path, string type, string? name)
    {
        _api.Reply = () => FileResponse(type);
        using var response = await _browser.GetAsync(Link + path);
        response.EnsureSuccessStatusCode();
        AssertPrivate(response);
        Assert.Equal("/api/public/report" + path, _api.Path);
        Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(name, response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData(File, "text/html")]
    [InlineData("/logo", "application/pdf")]
    public async Task A_file_outside_the_supported_formats_is_never_served(string path, string type)
    {
        _api.Reply = () => FileResponse(type);
        using var response = await _browser.GetAsync(Link + path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        AssertPrivate(response);
    }

    private static HttpResponseMessage FileResponse(string type)
    {
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = "receipt.pdf" };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static void AssertPrivate(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("noindex, nofollow", Assert.Single(response.Headers.GetValues("X-Robots-Tag")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    private sealed class ReportApi : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Reply { get; set; } = () => throw new InvalidOperationException();
        public string? Path { get; private set; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(Token, Assert.Single(request.Headers.GetValues(ReportLinkHeaders.Token)));
            Path = request.RequestUri!.PathAndQuery;
            Assert.DoesNotContain(Token, Path);
            return Task.FromResult(Reply());
        }
    }
}
