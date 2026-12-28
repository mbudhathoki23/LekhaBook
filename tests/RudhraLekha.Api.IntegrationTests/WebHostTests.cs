extern alias WebHost;

using System.Net;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RudhraLekha.UI.Services;
using WebApp = WebHost::RudhraLekha.Web.Components.App;

namespace RudhraLekha.Api.IntegrationTests;

/// <summary>Start the web entry point in memory. No development API, external network or persistent key ring.</summary>
public sealed class WebHostTests(WebHostTests.Host host) : IClassFixture<WebHostTests.Host>
{
    public sealed class Host : WebApplicationFactory<WebApp>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing")
                .UseSetting("Api:Embedded", "false")
                .UseSetting("Api:BaseUrl", "https://api.test/")
                .UseSetting("DataProtection:KeysPath", "")
                .ConfigureTestServices(services =>
                {
                    services.AddDataProtection().UseEphemeralDataProtectionProvider();
                    services.AddHttpClient("rudhralekha-api")
                        .ConfigurePrimaryHttpMessageHandler(() => new UnavailableApi());
                });
        }

        public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });

        private sealed class UnavailableApi : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [Fact]
    public async Task The_sitemap_contains_only_renderable_public_pages()
    {
        using var browser = host.Browser();
        var index = XDocument.Parse(await browser.GetStringAsync("/sitemap.xml"));
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        var pages = index.Descendants(ns + "loc").Select(e => new Uri(e.Value)).ToList();
        Assert.Contains(pages, p => p.AbsolutePath == "/");
        Assert.Contains(pages, p => p.AbsolutePath == "/pricing");
        Assert.Equal(pages.Count, pages.Distinct().Count());
        foreach (var url in pages)
        {
            var html = await browser.GetStringAsync(url.AbsolutePath);
            Assert.Contains($"rel=\"canonical\" href=\"{url.AbsoluteUri}\"", html);
            Assert.Contains("<h1", html);
            Assert.DoesNotContain("name=\"robots\" content=\"noindex\"", html);
        }

        var rules = await browser.GetStringAsync("/robots.txt");
        Assert.Contains("Disallow: /r/", rules);
        Assert.Contains("Disallow: /account/", rules);
    }

    [Theory]
    [InlineData("/signin")]
    [InlineData("/signup")]
    public async Task Account_pages_prerender_a_form_without_asking_the_api_for_a_session(string path)
    {
        using var browser = host.Browser();
        var html = await browser.GetStringAsync(path);
        Assert.Contains("type=\"password\"", html);
        Assert.Contains("rel=\"canonical\"", html);
    }

    [Fact]
    public void Production_session_cookies_require_https_when_the_proxy_terminates_tls()
    {
        using var production = host.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        var options = production.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var upstreamRequest = new DefaultHttpContext();
        upstreamRequest.Request.Scheme = "http";

        var cookie = options.Cookie.Build(upstreamRequest);

        Assert.Equal("lb.auth", options.Cookie.Name);
        Assert.True(cookie.Secure);
        Assert.True(cookie.HttpOnly);
    }

    [Theory]
    [InlineData("/signin", "lb.bind", "Antiforgery")]
    [InlineData("/culture/set?culture=ne", "lb.bind", "Culture")]
    public async Task Production_marks_every_cookie_secure_when_the_proxy_terminates_tls(string path, params string[] expected)
    {
        using var production = host.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        using var upstream = production.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://localhost"),
            AllowAutoRedirect = false,
        });

        using var response = await upstream.GetAsync(path);

        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect, response.StatusCode.ToString());
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        Assert.All(expected, name => Assert.Contains(cookies, c => c.Split('=')[0].Contains(name, StringComparison.Ordinal)));
        Assert.All(cookies, c => Assert.Contains("; secure", c, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Private_routes_stay_out_of_the_index_and_missing_pages_keep_the_site_error_page()
    {
        using var browser = host.Browser();
        var html = await browser.GetStringAsync("/settings");
        Assert.Contains("name=\"robots\" content=\"noindex\"", html);
        Assert.DoesNotContain("rel=\"canonical\"", html);

        using var missing = await browser.GetAsync("/unknown-public-page");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Page not found", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Changing_language_preserves_the_route_and_updates_subsequent_pages()
    {
        using var browser = host.Browser();
        var target = Uri.EscapeDataString("/pricing?mode=cloud&lang=en#plans");
        using var selection = await browser.GetAsync($"/culture/set?culture=ne&redirectUri={target}");
        Assert.Equal(HttpStatusCode.Redirect, selection.StatusCode);
        Assert.Equal("/pricing?mode=cloud&lang=ne#plans", selection.Headers.Location?.OriginalString);
        var html = await browser.GetStringAsync("/signin");
        Assert.Contains("<html lang=\"ne\"", html);
    }

    [Theory]
    [InlineData("/signup?lang=ne", true)]
    [InlineData("/signup", false)]
    [InlineData("/r/example_link?lang=ne", false)]
    public async Task A_language_link_is_remembered_for_the_pages_live_connection(string path, bool remembered)
    {
        using var browser = host.Browser();
        using var response = await browser.GetAsync(path);
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];
        Assert.Equal(remembered, cookies.Any(c => c.StartsWith(".AspNetCore.Culture=c%3Dne", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("/r/example_link")]
    [InlineData("/r/example_link/csv")]
    [InlineData("/r/example_link/logo")]
    [InlineData("/r/example_link/files/e7b26f62-cf9e-41df-a1b7-60aa228b72c6")]
    public async Task Production_middleware_preserves_the_shared_report_error_and_privacy_headers(string path)
    {
        using var browser = host.Browser();
        using var response = await browser.GetAsync(path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public void Browser_sessions_and_attachment_caches_stay_scoped_in_the_real_host()
    {
        using var first = host.Services.CreateScope();
        using var second = host.Services.CreateScope();
        Assert.NotSame(first.ServiceProvider.GetRequiredService<ISessionService>(), second.ServiceProvider.GetRequiredService<ISessionService>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<AttachmentContentCache>(), second.ServiceProvider.GetRequiredService<AttachmentContentCache>());
        Assert.False(first.ServiceProvider.GetRequiredService<IBackupService>().IsAvailable);
    }
}
