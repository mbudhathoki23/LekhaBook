using System.Threading.RateLimiting;
using RudhraLekha.Api.Endpoints;
using RudhraLekha.Api.Security;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;

namespace RudhraLekha.Api;

/// <summary>Registers and maps the API in the standalone or combined host.</summary>
public static class ApiHost
{
    public static void ConfigureServices(WebApplicationBuilder builder)
    {
        FileStore.ConfigureRootPath(builder.Configuration["Storage:RootPath"]);

        builder.Services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Rudhra Lekha API";
                document.Info.Version = "v1";
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    Description = "Paste the accessToken from POST /api/auth/login.",
                };
                document.Security ??= [];
                document.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("Bearer", document)] = [],
                });
                return Task.CompletedTask;
            });
        });
        builder.Services.AddProblemDetails();
        builder.Services.AddHealthChecks();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient(BillingEndpoints.GatewayHttpClient, c => c.Timeout = TimeSpan.FromSeconds(20));
        builder.Services.AddHostedService<BillingRecheckService>();
        builder.Services.AddSingleton(TimeProvider.System);

        // Persist data-protection keys in production (D4/D10) so bearer tokens survive restarts.
        if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
        {
            Directory.CreateDirectory(keysPath);
            builder.Services.AddDataProtection()
                .SetApplicationName("LekhaBook.Api")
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

        // PostgreSQL (books + Identity). In development the connection string comes from user secrets (README).
        // Read when first needed, so later configuration sources (tests, hosting) win.
        builder.Services.AddRudhraLekhaPostgres(sp => sp.GetRequiredService<IConfiguration>().GetConnectionString("LekhaBook")!);

        // Sign-in: ASP.NET Core Identity API endpoints. Email + password, bearer access token + refresh token
        // (decision D5). Company roles are NOT Identity roles; they live in CompanyMembers.
        builder.Services
            .AddIdentityApiEndpoints<AppUser>(o =>
            {
                o.User.RequireUniqueEmail = true;
                o.Password.RequiredLength = 8;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequireUppercase = false;
                o.Lockout.MaxFailedAccessAttempts = 5;
            })
            .AddErrorDescriber<AccountErrors>()
            .AddEntityFrameworkStores<AuthDbContext>();

        builder.Services.AddAuthorization();
        builder.Services.AddScoped<CompanyAccess>();
        builder.Services.AddScoped<IAuthorizationHandler, CompanyAccessHandler>();

        // Slow down sign-up spam and password guessing per IP. Token refresh and account-info calls are not
        // limited: many phones on one mobile carrier share a public IP (CGNAT) and refresh every hour.
        // Per-account guessing is stopped by the Identity lockout (5 attempts).
        // Behind a reverse proxy, configure UseForwardedHeaders so this sees client IPs (D4).
        string[] limitedAuthPaths = ["/api/auth/login", "/api/auth/register", "/api/auth/phone-available", "/api/auth/forgotPassword", "/api/auth/resendConfirmationEmail", "/api/auth/manage/2fa"];
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy("auth", http => limitedAuthPaths.Any(p => http.Request.Path.Equals(p, StringComparison.OrdinalIgnoreCase))
                ? RateLimitPartition.GetFixedWindowLimiter(
                    http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = http.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimits:AuthPerMinute", 60),
                        Window = TimeSpan.FromMinutes(1),
                    })
                : RateLimitPartition.GetNoLimiter("unlimited"));

            // Checkout and payment checks call the payment gateways, so each signed-in user gets a small allowance.
            o.AddPolicy(BillingEndpoints.RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
                CompanyAccess.UserId(http.User)?.ToString() ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = http.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimits:BillingPerMinute", 10),
                    Window = TimeSpan.FromMinutes(1),
                }));

            // Public report links. The web host calls these for all its visitors, so the limit is generous;
            // it limits visitors one by one itself.
            o.AddPolicy(ReportLinkEndpoints.RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = http.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimits:PublicReportsPerMinute", 1200),
                    Window = TimeSpan.FromMinutes(1),
                }));
        });
    }

    public static void Initialize(WebApplication app)
    {
        if (string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("LekhaBook")))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:LekhaBook is not set. See README, \"Local database\" (scripts/set-dev-database.ps1).");
        }

        if (app.Configuration.GetValue("Swagger:Enabled", app.Environment.IsDevelopment()))
        {
            // OpenAPI document at /openapi/v1.json and interactive Swagger UI at /swagger
            app.MapOpenApi();
            app.UseSwaggerUI(options =>
            {
                options.SwaggerEndpoint("/openapi/v1.json", "Rudhra Lekha API v1");
                options.DocumentTitle = "Rudhra Lekha API — Swagger";
                options.EnablePersistAuthorization();
            });
        }

        // Development defaults to migrating on startup; production opts in via Database:MigrateOnStartup=true.
        if (app.Configuration.GetValue("Database:MigrateOnStartup", app.Environment.IsDevelopment()))
        {
            using var scope = app.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<PostgresDbContext>().Database.Migrate();
            scope.ServiceProvider.GetRequiredService<AuthDbContext>().Database.Migrate();
        }

        if (BillingEndpoints.IsEnforcementEnabled(app.Configuration) && !BillingEndpoints.AnyGatewayEnabled(app.Configuration))
        {
            app.Logger.LogWarning("Billing:EnforceLimits is on but no payment gateway is enabled: users cannot pay when their trial ends.");
        }
    }

    public static bool IsApiRequest(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/api") ||
        context.Request.Path.StartsWithSegments("/health") ||
        context.Request.Path.StartsWithSegments("/openapi") ||
        context.Request.Path.StartsWithSegments("/swagger");

    public static void MapEndpoints(WebApplication app)
    {
        app.MapGet("/api/version", () => Results.Ok(new { version = AppVersion.Current })).AllowAnonymous();

        app.MapHealthChecks("/health");
        // Not ready until the database matches this version: an update that skipped its migrations shows here.
        app.MapGet("/health/ready", async (PostgresDbContext db, AuthDbContext auth) =>
            await db.Database.CanConnectAsync()
                && !(await db.Database.GetPendingMigrationsAsync()).Any()
                && !(await auth.Database.GetPendingMigrationsAsync()).Any()
                ? Results.Ok(new { status = "ready" })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));

        // /api/auth/register, /login, /refresh, /manage/info, …
        var auth = app.MapGroup("/api/auth");
        auth.AddEndpointFilter<IdentitySecurityFilter>();
        auth.MapIdentityApi<AppUser>().RequireRateLimiting("auth");
        app.MapAccountSecurityEndpoints();

        app.MapCompanyEndpoints();
        app.MapMasterEndpoints();
        app.MapTransactionEndpoints();
        app.MapInvoiceEndpoints();
        app.MapStockEndpoints();
        app.MapSyncEndpoints();
        app.MapReportLinkEndpoints();
        app.MapImportEndpoints();
        app.MapBookExtrasEndpoints();
        app.MapBillingEndpoints();
    }
}
