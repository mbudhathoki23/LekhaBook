using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using RudhraLekha.Client;
using RudhraLekha.UI;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Services;
using RudhraLekha.Web.Components;
using RudhraLekha.Web.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<AndroidRelease>();
builder.Services.AddHttpsRedirection(options => options.RedirectStatusCode = StatusCodes.Status301MovedPermanently);

if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
{
    Directory.CreateDirectory(keysPath);
    builder.Services.AddDataProtection()
        .SetApplicationName("LekhaBook.Web")
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

if (builder.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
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
var apiBase = new Uri(builder.Configuration["Api:BaseUrl"] ?? "http://localhost:5050/");
builder.Services.AddRudhraLekhaClient(apiBase, perUserScope: true);
// Development: running the web app runs the API too (D37). Api:AutoStart=false leaves it to you.
if (builder.Environment.IsDevelopment() && builder.Configuration.GetValue("Api:AutoStart", true)
    && apiBase is { IsLoopback: true, Scheme: "http" })
{
    builder.Services.AddHostedService(sp => new LocalApi(apiBase, builder.Environment,
        sp.GetRequiredService<ILogger<LocalApi>>()));
}

builder.Services.AddScoped<WebTokenStore>();
builder.Services.AddScoped<ITokenStore>(sp => sp.GetRequiredService<WebTokenStore>());
builder.Services.AddScoped<ILocalSettings, WebLocalSettings>();
builder.Services.AddMemoryCache(); // sign-in tickets; single server instance only (D4)

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "lb.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        // Production TLS may terminate before IIS passes the request to the app.
        o.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        // Matches the refresh token inside it, which isn't renewed in the cookie: web users sign in
        // again after 14 days (D13). Sliding renewal would only outlive the token it carries.
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.SlidingExpiration = false;
        o.LoginPath = "/signin";
    });
builder.Services.AddHttpContextAccessor();
builder.Services.AddPublicReports(); // public report links, see PublicReports

var app = builder.Build();

if (app.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
{
    app.UseForwardedHeaders();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.Use((http, next) =>
{
    // Report pages and downloads handle their own errors. Re-executing the site's 404 page
    // would mask temporary upstream failures and rate limits.
    if (http.Request.Path.StartsWithSegments(PublicReports.Prefix)
        && http.Features.Get<IStatusCodePagesFeature>() is { } pages)
    {
        pages.Enabled = false;
    }

    return next(http);
});
if (!app.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
{
    app.UseHttpsRedirection();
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
app.UseRequestLocalization(localization);

app.UseBrowserBinding();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAntiforgery();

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

app.Run();
