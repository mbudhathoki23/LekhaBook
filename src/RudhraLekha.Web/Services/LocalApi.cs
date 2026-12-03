using System.Diagnostics;

namespace RudhraLekha.Web.Services;

/// <summary>
/// Development only: starts RudhraLekha.Api with the web app unless it is already running, so running the web project
/// is enough (D37). The API stops itself when this process ends (StopWithProcess, in the API's Program.cs).
/// </summary>
public sealed class LocalApi(Uri baseAddress, IWebHostEnvironment env, ILogger<LocalApi> log) : IHostedService
{
    // The first start also builds the API.
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The web app starts listening only after this returns, so the first page finds the API ready.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(2) };
        if (await IsHealthyAsync(http, cancellationToken))
        {
            log.LogInformation("Using the API already running at {Url}.", baseAddress);
            return;
        }

        var project = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "RudhraLekha.Api", "RudhraLekha.Api.csproj"));
        if (!File.Exists(project))
        {
            log.LogWarning("The API is not running at {Url} and its project was not found at {Project}.", baseAddress, project);
            return;
        }

        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetDirectoryName(project)! };
        foreach (var argument in (string[])["run", "--project", project, "--no-launch-profile"])
        {
            start.ArgumentList.Add(argument);
        }

        // Visual Studio and "dotnet watch" give this process hooks that are meant for the web app only.
        start.Environment.Remove("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES");
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ASPNETCORE_URLS"] = baseAddress.GetLeftPart(UriPartial.Authority);
        start.Environment["StopWithProcess"] = Environment.ProcessId.ToString();

        log.LogInformation("Starting the API at {Url}.", baseAddress);
        using var process = Process.Start(start)!;
        var waited = Stopwatch.StartNew();
        while (!process.HasExited && waited.Elapsed < StartTimeout)
        {
            if (await IsHealthyAsync(http, cancellationToken))
            {
                log.LogInformation("The API is ready.");
                return;
            }

            await Task.Delay(500, cancellationToken);
        }

        log.LogError("The API did not start at {Url}. See its messages above, or run src/RudhraLekha.Api by itself.", baseAddress);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task<bool> IsHealthyAsync(HttpClient http, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync("health", cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
