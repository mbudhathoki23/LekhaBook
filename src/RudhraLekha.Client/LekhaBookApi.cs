using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

/// <summary>
/// HTTP calls to RudhraLekha.Api. Sets the bearer token on each request itself (not via a DI
/// DelegatingHandler, whose scope would differ on the web host), refreshes once on 401 and retries.
/// Register per user session: Scoped on the web host, Singleton in the MAUI app.
/// </summary>
public sealed class RudhraLekhaApi(HttpClient http, ITokenStore tokenStore, TimeProvider clock)
{
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _tokenWrites = new(1, 1);
    private readonly Lock _sessionGate = new();
    private long _loginAttempt;
    private Session? _session;
    internal Session? Current => Volatile.Read(ref _session);

    // Refresh rotates tokens within a session. Only sign-in or sign-out replaces the session itself.
    internal sealed class Session(ApiTokens tokens)
    {
        public volatile ApiTokens Tokens = tokens;
    }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Raised when the server rejects the refresh token: the user must sign in again.</summary>
    public event EventHandler? SessionExpired;

    public bool HasTokens => Current is not null;

    public void SetTokens(ApiTokens? tokens)
    {
        lock (_sessionGate)
        {
            ReplaceSession(tokens);
        }
    }

    internal bool TryEndSession(Session session)
    {
        lock (_sessionGate)
        {
            if (session != Current) return false;
            ReplaceSession(null);
            return true;
        }
    }

    // Only the state transition is locked. A sign-out also cancels a login that began signed out.
    private void ReplaceSession(ApiTokens? tokens)
    {
        _loginAttempt++;
        Volatile.Write(ref _session, tokens is null ? null : new Session(tokens));
    }

    // ---------------- Auth ----------------

    public async Task<LoginResult> LoginAsync(string email, string password,
        string? twoFactorCode = null, string? recoveryCode = null)
    {
        long attempt;
        lock (_sessionGate)
        {
            attempt = ++_loginAttempt;
        }

        var result = await SendAsync<TokenResponse>(HttpMethod.Post, "/api/auth/login",
            new { email, password, twoFactorCode, twoFactorRecoveryCode = recoveryCode }, authenticated: false);
        if (!result.Ok)
        {
            if (result.StatusCode == 401 && result.Error == "RequiresTwoFactor")
            {
                return new(null, null, RequiresTwoFactor: true);
            }

            return new(null, result.StatusCode == 401
                ? (twoFactorCode is not null || recoveryCode is not null
                    ? "The sign-in details or verification code are incorrect. Please try again."
                    : "Email, phone number or password is incorrect.")
                : result.Error);
        }

        if (ToTokens(result.Value) is not { } tokens)
        {
            return new(null, "The server returned an invalid sign-in response.");
        }

        lock (_sessionGate)
        {
            if (attempt != _loginAttempt) return new(null, "Your session changed. Please try again.");
            ReplaceSession(tokens);
        }

        return new(tokens, null);
    }

    public Task<ApiResult<PhoneAvailability>> PhoneAvailableAsync(string phone) =>
        SendAsync<PhoneAvailability>(HttpMethod.Get, $"/api/auth/phone-available?phone={Uri.EscapeDataString(phone)}", null, authenticated: false);

    public async Task<ApiResult<bool>> RegisterAsync(string email, string password)
    {
        var result = await SendAsync<JsonElement>(HttpMethod.Post, "/api/auth/register", new { email, password }, authenticated: false);
        return new(result.Ok, result.Error, result.StatusCode);
    }

    /// <summary>
    /// Gets a new access token. Returns true on success; false if the server rejected the refresh token
    /// (raises <see cref="SessionExpired"/>); throws <see cref="HttpRequestException"/> when offline.
    /// </summary>
    public Task<bool> RefreshAsync() =>
        Current is { } session ? RefreshAsync(session, session.Tokens) : Task.FromResult(false);

    private async Task<bool> RefreshAsync(Session session, ApiTokens attempted)
    {
        await _refreshLock.WaitAsync();
        try
        {
            if (session != Current) return false;
            // A second 401 for the old token can arrive even after the first refresh has completed.
            if (!ReferenceEquals(attempted, session.Tokens)) return true;

            using var response = await http.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = attempted.RefreshToken }, Json);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            {
                if (TryEndSession(session))
                {
                    SessionExpired?.Invoke(this, EventArgs.Empty);
                }

                return false;
            }

            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<TokenResponse>(Json);
            var refreshed = ToTokens(body) ?? throw new JsonException("The refresh response contains invalid tokens.");
            await _tokenWrites.WaitAsync();
            try
            {
                if (session != Current) return false;
                session.Tokens = refreshed;
                await tokenStore.UpdateAsync(session.Tokens);
                return session == Current;
            }
            finally
            {
                _tokenWrites.Release();
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    // Serialize the storage writes only. Signing out never waits for a slow network response.
    internal async Task ClearStoredTokensAsync()
    {
        await _tokenWrites.WaitAsync();
        try
        {
            if (Current is null) await tokenStore.ClearAsync();
        }
        finally
        {
            _tokenWrites.Release();
        }
    }

    internal async Task<bool> SaveCurrentTokensAsync(string? returnUrl)
    {
        var session = Current;
        await _tokenWrites.WaitAsync();
        try
        {
            return session is not null && session == Current && await tokenStore.SaveAsync(session.Tokens, returnUrl);
        }
        finally
        {
            _tokenWrites.Release();
        }
    }

    public Task<ApiResult<T>> GetAsync<T>(string path) => SendAsync<T>(HttpMethod.Get, path, null);

    public Task<ApiResult<T>> SendAsync<T>(HttpMethod method, string path, object? body, bool authenticated = true) =>
        SendCoreAsync(method, path, body is null ? null : JsonContent.Create(body, options: Json), authenticated, ReadAsync<T>);

    public Task<ApiResult<T>> SendContentAsync<T>(HttpMethod method, string path, HttpContent content) =>
        SendCoreAsync(method, path, content, true, ReadAsync<T>);

    public Task<ApiResult<AttachmentFile>> GetFileAsync(string path) =>
        SendCoreAsync(HttpMethod.Get, path, null, true, ReadFileAsync);

    /// <summary>Only non-seekable files need a replay buffer when an upload has to be sent again.</summary>
    internal async Task<ApiResult<T>> UploadAsync<T>(
        HttpMethod method, string path, Stream stream, string name, string contentType, long limit,
        Guid? transactionId = null, Guid? attachmentId = null, Guid? invoiceId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (stream.CanSeek && stream.Length - stream.Position > limit)
        {
            return new(default, "File too large.", 413);
        }

        var session = Current;
        using var content = new MultipartFormDataContent();
        var file = new UploadContent(stream);
        content.Add(file, "file", name);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        if (transactionId.HasValue) content.Add(new StringContent(transactionId.Value.ToString()), "transactionId");
        if (invoiceId.HasValue) content.Add(new StringContent(invoiceId.Value.ToString()), "invoiceId");
        if (attachmentId.HasValue) content.Add(new StringContent(attachmentId.Value.ToString()), "attachmentId");

        if (!stream.CanSeek)
        {
            try
            {
                await file.LoadIntoBufferAsync(limit, ct);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
            {
                return new(default, "File too large.", 413);
            }
        }

        if (session != Current) return SessionChanged<T>();
        return await SendCoreAsync(method, path, content, true, ReadAsync<T>, ct);
    }

    private async Task<ApiResult<T>> SendCoreAsync<T>(
        HttpMethod method, string path, HttpContent? content, bool authenticated,
        Func<HttpResponseMessage, Task<ApiResult<T>>> read, CancellationToken ct = default)
    {
        using var ownedContent = content;
        var session = authenticated ? Current : null;
        try
        {
            var tokens = session?.Tokens;
            if (session is not null && (tokens!.AccessToken is null
                || tokens.AccessTokenExpiresAtUtc <= clock.GetUtcNow().UtcDateTime.AddSeconds(30)))
            {
                if (!await RefreshAsync(session, tokens)) return SessionChanged<T>();
                tokens = session.Tokens;
            }

            for (var attempt = 0; ; attempt++)
            {
                if (authenticated && session != Current) return SessionChanged<T>();
                using var request = new HttpRequestMessage(method, path) { Content = content };
                if (tokens?.AccessToken is { } token)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                using var response = await http.SendAsync(request, ct);
                if (authenticated && session != Current) return SessionChanged<T>();
                if (attempt != 0 || response.StatusCode != HttpStatusCode.Unauthorized || session is null)
                {
                    var result = await read(response);
                    return authenticated && session != Current ? SessionChanged<T>() : result;
                }

                // Keep the body alive when disposing the first request. Only one retry is allowed.
                request.Content = null;
                if (!await RefreshAsync(session, tokens!)) return SessionChanged<T>();
                tokens = session.Tokens;
            }
        }
        catch (HttpRequestException)
        {
            return new(default, "Can't reach the server. Check your internet connection.", 0);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(default, "The server took too long to answer.", 0);
        }
        catch (JsonException)
        {
            return InvalidResponse<T>();
        }
    }

    internal static ApiResult<T> InvalidResponse<T>() => new(default, "The server returned an invalid response.", 502);

    private ApiResult<T> SessionChanged<T>() => Current is null
        ? new(default, "Please sign in again.", 401)
        : new(default, "Your session changed. Please try again.", 409);

    private static async Task<ApiResult<AttachmentFile>> ReadFileAsync(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            return new(default, await ErrorMessageAsync(response), status);
        }

        var bytes = await response.Content.ReadAsByteArrayAsync();
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var disposition = response.Content.Headers.ContentDisposition;
        var fileName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? "file";
        return new(new AttachmentFile(fileName, contentType, bytes), null, status);
    }

    private static async Task<ApiResult<T>> ReadAsync<T>(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            {
                // Deletes and registration acknowledge success without returning a resource.
                if (typeof(T) == typeof(bool)) return new((T)(object)true, null, status);
                return typeof(T) == typeof(JsonElement) ? new(default, null, status) : InvalidResponse<T>();
            }

            var value = await response.Content.ReadFromJsonAsync<T>(Json);
            return value is null ? InvalidResponse<T>() : new(value, null, status);
        }

        if (response.StatusCode == HttpStatusCode.Conflict && typeof(T) == typeof(TransactionDto))
        {
            try
            {
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = problem.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    && type.GetString() == DuplicateTransactionWarning.ProblemType
                    && root.TryGetProperty("duplicateWarning", out var warning)
                    && warning.Deserialize<DuplicateTransactionWarning>(Json) is { Matches.Count: > 0 } duplicate)
                {
                    return new(default, "Possible duplicate entry.", status) { DuplicateWarning = duplicate };
                }
            }
            catch (JsonException)
            {
                // Use the regular error path if the response doesn't contain a duplicate warning.
            }
        }

        return new(default, await ErrorMessageAsync(response), status);
    }

    /// <summary>Turns ProblemDetails / validation errors / Identity errors into one readable message.</summary>
    private static async Task<string> ErrorMessageAsync(HttpResponseMessage response)
    {
        var fallback = response.StatusCode switch
        {
            HttpStatusCode.Forbidden => "You don't have permission to do that.",
            HttpStatusCode.NotFound => "Not found.",
            HttpStatusCode.TooManyRequests => "Too many attempts. Please wait a minute and try again.",
            _ => $"Something went wrong ({(int)response.StatusCode}).",
        };

        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return fallback;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                var messages = errors.EnumerateObject()
                    .Where(p => p.Value.ValueKind == JsonValueKind.Array)
                    .SelectMany(p => p.Value.EnumerateArray())
                    .Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => v.GetString())
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Distinct()
                    .ToList();
                if (messages.Count > 0)
                {
                    return string.Join(" ", messages);
                }
            }

            if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                && detail.GetString() is { Length: > 0 } d)
            {
                return d;
            }
        }
        catch (JsonException)
        {
            // Not JSON: use the fallback.
        }

        return fallback;
    }

    private ApiTokens? ToTokens(TokenResponse? response)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (response is null || string.IsNullOrWhiteSpace(response.AccessToken)
            || string.IsNullOrWhiteSpace(response.RefreshToken) || response.ExpiresIn <= 0
            || response.ExpiresIn > (DateTime.MaxValue.Ticks - now.Ticks) / TimeSpan.TicksPerSecond)
        {
            return null;
        }

        return new(response.AccessToken, response.RefreshToken, now.AddSeconds(response.ExpiresIn));
    }

    private sealed record TokenResponse(string TokenType, string AccessToken, long ExpiresIn, string RefreshToken);
}

public sealed record LoginResult(ApiTokens? Value, string? Error, bool RequiresTwoFactor = false)
{
    public bool Ok => Error is null && !RequiresTwoFactor;
}
