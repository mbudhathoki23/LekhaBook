using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Options;
using RudhraLekha.Api;
using RudhraLekha.Api.Security;
using RudhraLekha.Client;
using RudhraLekha.UI;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Services;
using RudhraLekha.Web.Components;
using RudhraLekha.Web.Services;

if (args is ["--check-database"] or ["--prepare-database"])
{
    Environment.ExitCode = await DatabaseDeployment.RunAsync(applyMigrations: args[0] == "--prepare-database");
    return;
}

var seedDemoAccount = args is ["--seed-demo-account"];
var builder = WebApplication.CreateBuilder(seedDemoAccount ? [] : args);
var embeddedApi = builder.Configuration.GetValue("Api:Embedded", true);
if (embeddedApi)
{
    ApiHost.ConfigureServices(builder);
}

builder.Services.AddSingleton<AndroidRelease>();
builder.Services.AddHttpsRedirection(options => options.RedirectStatusCode = StatusCodes.Status301MovedPermanently);

if (!embeddedApi && builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
{
    Directory.CreateDirectory(keysPath);
    builder.Services.AddDataProtection()
        .SetApplicationName("LekhaBook.Web")
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

if (!embeddedApi && builder.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    });
}

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Shared UI + browser-host implementations (the web app is online-only in v1, decision D1).
builder.Services.AddRudhraLekhaUI();
builder.Services.AddSingleton<IPlatformInfo, WebPlatformInfo>();
builder.Services.AddSingleton<IDocumentCapture, BrowserDocumentCapture>();
builder.Services.AddSingleton<IConnectivityService, WebConnectivityService>();
builder.Services.AddSingleton<ISyncService, OnlineOnlySyncService>();
builder.Services.AddScoped<ILanguageService, WebLanguageService>(); // culture cookie, see WebCulture

// Sign-in (D13). Everything that holds a user's tokens is Scoped = one per browser circuit.
var apiBase = new Uri(builder.Configuration["Api:BaseUrl"]
    ?? (embeddedApi ? "http://localhost:5121/" : "http://localhost:5050/"));
builder.Services.AddRudhraLekhaClient(apiBase, perUserScope: true);

builder.Services.AddScoped<WebTokenStore>();
builder.Services.AddScoped<ITokenStore>(sp => sp.GetRequiredService<WebTokenStore>());
builder.Services.AddScoped<ILocalSettings, WebLocalSettings>();
builder.Services.AddMemoryCache(); // sign-in tickets; single server instance only (D4)

const string hostAuthenticationScheme = "LekhaBook.Host";
var authentication = builder.Services.AddAuthentication(options =>
{
    if (embeddedApi)
    {
        // Keep Identity's composite scheme available for API requests.
        options.DefaultAuthenticateScheme = hostAuthenticationScheme;
        options.DefaultChallengeScheme = hostAuthenticationScheme;
    }
    else
    {
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    }
});
if (embeddedApi)
{
    authentication.AddPolicyScheme(hostAuthenticationScheme, null, options =>
    {
        options.ForwardDefaultSelector = context => ApiHost.IsApiRequest(context)
            ? context.RequestServices.GetRequiredService<IOptions<AuthenticationOptions>>().Value.DefaultScheme
            : CookieAuthenticationDefaults.AuthenticationScheme;
    });
}

authentication
    .AddCookie(o =>
    {
        o.Cookie.Name = "lb.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        // Production TLS may terminate before IIS passes the request to the app.
        o.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        if (embeddedApi && builder.Configuration["WebDataProtection:KeysPath"] is { Length: > 0 } webKeysPath)
        {
            o.DataProtectionProvider = DataProtectionProvider.Create(
                Directory.CreateDirectory(webKeysPath), keys => keys.SetApplicationName("LekhaBook.Web"));
        }
        // Matches the refresh token inside it, which isn't renewed in the cookie: web users sign in
        // again after 14 days (D13). Sliding renewal would only outlive the token it carries.
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.SlidingExpiration = false;
        o.LoginPath = "/signin";
    });
builder.Services.AddHttpContextAccessor();
builder.Services.AddPublicReports(); // public report links, see PublicReports

await using var app = builder.Build();
if (seedDemoAccount)
{
    if (!embeddedApi)
    {
        throw new InvalidOperationException("The demo account requires the combined API and Web host.");
    }

    Environment.ExitCode = await DemoAccount.SeedAsync(app.Services, app.Configuration["DemoAccount:Password"]);
    return;
}

if (embeddedApi)
{
    ApiHost.Initialize(app);
}

bool IsApi(HttpContext context) => embeddedApi && ApiHost.IsApiRequest(context);

if (app.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
{
    app.UseForwardedHeaders();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    // TLS may end at the proxy, so requests can look like plain HTTP here. This marks every cookie Secure on its way out.
    // Don't set it in the antiforgery options instead: they refuse requests that look like HTTP.
    app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always });
}
if (embeddedApi)
{
    app.UseWhen(IsApi, api => api.UseExceptionHandler());
}
app.UseWhen(context => !IsApi(context), web =>
{
    if (!app.Environment.IsDevelopment())
    {
        web.UseExceptionHandler("/Error", createScopeForErrors: true);
    }
});
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.Use((http, next) =>
{
    // API endpoints and shared reports return their own errors and rate limits.
    if ((IsApi(http) || http.Request.Path.StartsWithSegments(PublicReports.Prefix))
        && http.Features.Get<IStatusCodePagesFeature>() is { } pages)
    {
        pages.Enabled = false;
    }

    return next(http);
});
if (!app.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
{
    app.UseWhen(context => !app.Environment.IsDevelopment() || !IsApi(context), branch => branch.UseHttpsRedirection());
}

// A shared URL can select the language. The cookie remembers the choice on other routes.
var cultures = Languages.Supported.Select(l => Languages.CultureFor(l.Code)).ToList();
var localization = new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture(Languages.English),
    SupportedCultures = cultures,
    SupportedUICultures = cultures,
};
localization.RequestCultureProviders =
[
    new QueryStringRequestCultureProvider { QueryStringKey = "lang", UIQueryStringKey = "lang" },
    new CookieRequestCultureProvider(),
];
app.UseWhen(context => !IsApi(context), web =>
{
    web.UseRequestLocalization(localization);
    web.UseLanguageLinks();
    web.UseBrowserBinding();
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

if (embeddedApi)
{
    app.UseDemoAccountRestrictions();
    app.UsePlanReadOnly();
    ApiHost.MapEndpoints(app);
}

app.MapStaticAssets();
app.MapMethods("/sitemap.xml", [HttpMethods.Get, HttpMethods.Head], () =>
    Results.Text(PublicSite.Sitemap(), "application/xml"));
app.MapMethods("/robots.txt", [HttpMethods.Get, HttpMethods.Head], () =>
    Results.Text($"User-agent: *\nDisallow: /account/\nDisallow: /r/\nSitemap: {PublicSite.Origin}/sitemap.xml\n", "text/plain"));
app.MapMethods("/favicon.ico", [HttpMethods.Get, HttpMethods.Head], () =>
    Results.Redirect("/_content/RudhraLekha.UI/branding/favicon.ico", permanent: true));
app.MapMethods("/download/android", [HttpMethods.Get, HttpMethods.Head], (AndroidRelease release) =>
{
    if (release.LocalPath is { } signedApk)
    {
        return Results.File(signedApk, "application/vnd.android.package-archive", AndroidRelease.SignedFileName, enableRangeProcessing: true);
    }

    return release.ExternalUrl is { } url ? Results.Redirect(url.AbsoluteUri) : Results.NotFound();
});
app.MapWebSignInEndpoints();
app.MapWebCultureEndpoints();
app.MapPublicReports();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddAdditionalAssemblies(typeof(RudhraLekha.UI.Routes).Assembly)
    .Add(endpoint =>
    {
        if (endpoint is RouteEndpointBuilder route && route.RoutePattern.RawText is { } path
            && PublicSite.ForPath(PublicSite.NormalizePath(path)) is not null)
        {
            endpoint.Metadata.Add(new HttpMethodMetadata([HttpMethods.Get, HttpMethods.Head, HttpMethods.Post]));
        }
    });

await app.RunAsync();
