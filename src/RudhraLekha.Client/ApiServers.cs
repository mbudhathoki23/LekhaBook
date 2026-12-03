using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

/// <inheritdoc cref="IApiServers"/>
public sealed class ApiServers : IApiServers
{
    public const string BuiltInId = "default";

    private const string ListKey = "api.servers";
    private const string ActiveKey = "api.active";
    private const int MaxCustom = 8;

    private readonly ILocalSettings _settings;
    private readonly ApiServer _builtIn;
    private readonly List<ApiServer> _custom = [];
    private readonly Task _loading;
    private ApiServer _active;

    /// <param name="builtIn">The address from the host's configuration. Always in the list, never removable.</param>
    /// <param name="canEdit">False on the web host.</param>
    public ApiServers(Uri builtIn, ILocalSettings settings, bool canEdit)
    {
        _settings = settings;
        CanEdit = canEdit;
        _builtIn = new ApiServer(BuiltInId, "Default", Normalize(builtIn), IsBuiltIn: true);
        _active = _builtIn;

        // The device keeps these in Preferences, which answer at once, so the active address is known before the
        // first API call even though no screen has asked for it yet.
        _loading = LoadAsync();
    }

    public bool CanEdit { get; }

    public IReadOnlyList<ApiServer> Servers => [_builtIn, .. _custom];

    public ApiServer Active => _active;

    public event EventHandler? Changed;

    public Task InitializeAsync() => _loading;

    public async Task<ApiServerError> AddAsync(string name, string address)
    {
        if (!CanEdit)
        {
            return ApiServerError.NotEditable;
        }

        name = (name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return ApiServerError.NameRequired;
        }

        var error = Validate(address, out var uri);
        if (error != ApiServerError.None)
        {
            return error;
        }

        if (_custom.Count >= MaxCustom)
        {
            return ApiServerError.TooMany;
        }

        if (Servers.Any(s => s.Address == uri))
        {
            return ApiServerError.Duplicate;
        }

        _custom.Add(new ApiServer(Guid.NewGuid().ToString("N"), name.Length > 40 ? name[..40] : name, uri!, IsBuiltIn: false));
        await SaveAsync();
        Changed?.Invoke(this, EventArgs.Empty);
        return ApiServerError.None;
    }

    public async Task<ApiServerError> RemoveAsync(string id)
    {
        if (!CanEdit)
        {
            return ApiServerError.NotEditable;
        }

        var server = _custom.FirstOrDefault(s => s.Id == id);
        if (server is null)
        {
            return ApiServerError.Unknown;
        }

        _custom.Remove(server);
        if (_active.Id == id)
        {
            _active = _builtIn;
        }

        await SaveAsync();
        Changed?.Invoke(this, EventArgs.Empty);
        return ApiServerError.None;
    }

    public async Task<ApiServerError> SetActiveAsync(string id)
    {
        if (!CanEdit)
        {
            return ApiServerError.NotEditable;
        }

        var server = Servers.FirstOrDefault(s => s.Id == id);
        if (server is null)
        {
            return ApiServerError.Unknown;
        }

        if (_active.Id != server.Id)
        {
            _active = server;
            await SaveAsync();
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return ApiServerError.None;
    }

    /// <summary>
    /// An address the app may send tokens to. Plain http is only for this PC, the Android emulator and the local
    /// network (a test server); anything on the internet must use https.
    /// </summary>
    public static ApiServerError Validate(string? address, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || string.IsNullOrEmpty(parsed.Host))
        {
            return ApiServerError.InvalidAddress;
        }

        if (parsed.Scheme == "http" && !IsLocalHost(parsed))
        {
            return ApiServerError.NeedsHttps;
        }

        uri = Normalize(parsed);
        return ApiServerError.None;
    }

    private static Uri Normalize(Uri uri)
    {
        var text = uri.GetLeftPart(UriPartial.Path);
        return new Uri(text.EndsWith('/') ? text : text + "/");
    }

    private static bool IsLocalHost(Uri uri)
    {
        if (uri.IsLoopback || uri.Host == "10.0.2.2" || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(uri.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    private async Task LoadAsync()
    {
        if (!CanEdit)
        {
            return;
        }

        try
        {
            if (await _settings.GetAsync(ListKey) is { } json
                && JsonSerializer.Deserialize<List<Stored>>(json) is { } stored)
            {
                _custom.Clear();
                foreach (var s in stored.Take(MaxCustom))
                {
                    // Re-checked on load: a setting that was edited by hand must not send tokens somewhere unsafe.
                    if (Validate(s.Address, out var uri) == ApiServerError.None && !string.IsNullOrWhiteSpace(s.Id) && s.Id != BuiltInId)
                    {
                        _custom.Add(new ApiServer(s.Id, s.Name, uri!, IsBuiltIn: false));
                    }
                }
            }

            var activeId = await _settings.GetAsync(ActiveKey);
            _active = Servers.FirstOrDefault(s => s.Id == activeId) ?? _builtIn;
        }
        catch (JsonException)
        {
            _custom.Clear();
            _active = _builtIn;
        }
    }

    private async Task SaveAsync()
    {
        await _settings.SetAsync(ListKey,
            JsonSerializer.Serialize(_custom.Select(s => new Stored(s.Id, s.Name, s.Address.ToString())).ToList()));
        await _settings.SetAsync(ActiveKey, _active.IsBuiltIn ? null : _active.Id);
    }

    private sealed record Stored(string Id, string Name, string Address);
}

/// <summary>
/// Sends every API call to the server the user chose. The HTTP client is built with the configured address;
/// this swaps scheme, host, port and any path prefix before the call leaves.
/// </summary>
public sealed class ActiveServerHandler(IApiServers servers) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var configured = servers.Servers[0].Address;
        var target = servers.Active.Address;
        if (request.RequestUri is { } uri && target != configured && configured.IsBaseOf(uri))
        {
            request.RequestUri = new Uri(target, configured.MakeRelativeUri(uri));
        }

        return base.SendAsync(request, cancellationToken);
    }
}
