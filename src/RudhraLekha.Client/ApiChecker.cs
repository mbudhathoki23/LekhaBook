using System.Diagnostics;
using System.Net;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

/// <inheritdoc cref="IApiChecker"/>
public sealed class ApiChecker(IHttpClientFactory http, TimeProvider clock) : IApiChecker
{
    public const string ClientName = "rudhralekha-check";

    private const string NoCompany = "00000000-0000-0000-0000-000000000000";

    /// <summary>
    /// Only reads, and nothing that needs a sign-in: an API that is running answers a protected call with 401, which
    /// also shows the route exists. A 404 there means the server runs a different version of the API.
    /// </summary>
    private static readonly Probe[] Probes =
    [
        new("/health", Protected: false),
        new("/health/ready", Protected: false),
        new("/api/auth/manage/info", Protected: true),
        new("/api/me", Protected: true),
        new($"/api/companies/{NoCompany}/sync/pull", Protected: true),
        new("/api/billing/status", Protected: true),
    ];

    public async Task<ApiCheckReport> CheckAsync(ApiServer server, CancellationToken cancellationToken = default)
    {
        var results = await Task.WhenAll(Probes.Select(p => RunAsync(server.Address, p, cancellationToken)));
        return new ApiCheckReport(server, clock.GetUtcNow().UtcDateTime, results);
    }

    private async Task<ApiCheckResult> RunAsync(Uri baseAddress, Probe probe, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            using var client = http.CreateClient(ClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseAddress, probe.Path.TrimStart('/')));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var (state, issue) = Classify(probe, response.StatusCode);
            return new ApiCheckResult("GET", probe.Path, (int)response.StatusCode, timer.ElapsedMilliseconds, state, issue);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // HttpClient's own timeout.
            return new ApiCheckResult("GET", probe.Path, null, timer.ElapsedMilliseconds, ApiCheckState.Failed, ApiCheckIssue.Timeout);
        }
        catch (HttpRequestException)
        {
            return new ApiCheckResult("GET", probe.Path, null, timer.ElapsedMilliseconds, ApiCheckState.Failed, ApiCheckIssue.Unreachable);
        }
    }

    public static (ApiCheckState State, ApiCheckIssue Issue) Classify(Probe probe, HttpStatusCode status)
    {
        var code = (int)status;
        if (code is >= 200 and < 300)
        {
            return (ApiCheckState.Ok, ApiCheckIssue.None);
        }

        if (probe.Protected && status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (ApiCheckState.Ok, ApiCheckIssue.NeedsSignIn);
        }

        return status switch
        {
            HttpStatusCode.ServiceUnavailable when probe.Path == "/health/ready" => (ApiCheckState.Degraded, ApiCheckIssue.NotReady),
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => (ApiCheckState.Failed, ApiCheckIssue.RouteMissing),
            HttpStatusCode.TooManyRequests => (ApiCheckState.Degraded, ApiCheckIssue.RateLimited),
            _ when code >= 500 => (ApiCheckState.Failed, ApiCheckIssue.ServerError),
            _ => (ApiCheckState.Failed, ApiCheckIssue.Unexpected),
        };
    }

    public sealed record Probe(string Path, bool Protected);
}
