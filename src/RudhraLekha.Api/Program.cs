using RudhraLekha.Api;
using RudhraLekha.Api.Security;

if (args is ["--check-database"] or ["--prepare-database"])
{
    Environment.ExitCode = await DatabaseDeployment.RunAsync(applyMigrations: args[0] == "--prepare-database");
    return;
}

var builder = WebApplication.CreateBuilder(args);

ApiHost.ConfigureServices(builder);

var app = builder.Build();

ApiHost.Initialize(app);

if (app.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
{
    app.UseForwardedHeaders();
}

app.UseExceptionHandler();
// Not in development: the clients call http://localhost:5050, and a redirect to HTTPS (the "https" launch profile)
// drops their bearer token, so signing in fails.
if (!app.Environment.IsDevelopment() && !app.Configuration.GetValue("Proxy:TrustForwardedHeaders", false))
{
    app.UseHttpsRedirection();
}
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseDemoAccountRestrictions();
app.UsePlanReadOnly();
ApiHost.MapEndpoints(app);
app.MapGet("/", () => Results.Ok(new
{
    service = "Rudhra Lekha API",
    health = "/health",
    readiness = "/health/ready",
})).AllowAnonymous();

app.Run();

// Lets the integration tests start the API with WebApplicationFactory<Program>.
public partial class Program;
