using System.Text.Json;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

/// <summary>
/// Sign-in state for both hosts. Offline-first: if the server can't be reached, a saved session stays
/// signed in using the cached profile; only a rejected refresh token signs the user out.
/// </summary>
public sealed class SessionService : ISessionService
{
    private const string CachedMeKey = "session.me";
    private const string LastCompanyKey = "session.company";
    private const string LocalModeKey = "session.local_mode";

    private readonly RudhraLekhaApi _api;
    private readonly ITokenStore _tokens;
    private readonly ILocalSettings _settings;
    private readonly IEnumerable<IUserChangeListener> _listeners;
    private readonly IDeviceUnlock? _deviceUnlock;
    private readonly ILocalSessionProvider? _localProvider;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    public SessionService(RudhraLekhaApi api, ITokenStore tokens, ILocalSettings settings,
        IEnumerable<IUserChangeListener> listeners, IDeviceUnlock? deviceUnlock = null,
        ILocalSessionProvider? localProvider = null)
    {
        _api = api;
        _tokens = tokens;
        _settings = settings;
        _listeners = listeners;
        _deviceUnlock = deviceUnlock;
        _localProvider = localProvider;
        _api.SessionExpired += OnSessionExpired;
    }

    /// <summary>The server rejected the refresh token: this is the one place that signs the user out for it.</summary>
    private async void OnSessionExpired(object? sender, EventArgs e)
    {
        try
        {
            await ClearSessionAsync(clearStoredTokens: true);
        }
        catch (Exception)
        {
            // Event handler: never let a storage/navigation failure crash the app.
        }
    }

    public bool IsInitialized { get; private set; }

    public bool IsSignedIn => Me is not null;

    public bool IsLocked { get; private set; }

    public bool IsOffline { get; private set; }

    public bool IsLocalMode { get; private set; }

    public bool SupportsLocalMode => _localProvider is not null;

    public MeResponse? Me { get; private set; }

    public CompanySummary? CurrentCompany { get; private set; }

    public string? UserName => Me?.DisplayName ?? Me?.Email;

    public string? CompanyName => CurrentCompany?.Name;

    public event EventHandler? Changed;

    public async Task InitializeAsync()
    {
        if (IsInitialized)
        {
            return;
        }

        await _initLock.WaitAsync();
        try
        {
            if (IsInitialized)
            {
                return;
            }

            if (_deviceUnlock is not null && (await _deviceUnlock.GetStateAsync()).Enabled)
            {
                // No token, cached profile, company or local database is opened before device proof.
                IsLocked = true;
                if ((await _deviceUnlock.UnlockAsync()).Succeeded)
                {
                    await RestoreSavedSessionAsync();
                }
            }
            else
            {
                await RestoreSavedSessionAsync();
            }

            IsInitialized = true;
        }
        finally
        {
            _initLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<SignInOutcome> SignInAsync(string email, string password, string? returnUrl,
        string? twoFactorCode = null, string? recoveryCode = null)
    {
        var login = await _api.LoginAsync(email.Trim(), password, twoFactorCode, recoveryCode);
        if (!login.Ok)
        {
            return new(login.Error, RequiresTwoFactor: login.RequiresTwoFactor);
        }

        return await CompleteSignInAsync(returnUrl, "Signed in, but your profile couldn't be loaded. Please try again.");
    }

    public async Task<SignInOutcome> UnlockAsync()
    {
        await _initLock.WaitAsync();
        try
        {
            if (IsSignedIn)
            {
                return new(null);
            }

            if (!IsLocked || _deviceUnlock is null)
            {
                return new("Please sign in with your account password.");
            }

            var proof = await _deviceUnlock.UnlockAsync();
            if (!proof.Succeeded)
            {
                return new(proof.Error ?? "Device unlock was cancelled. Please try again or use your account password.");
            }

            await RestoreSavedSessionAsync();
            Changed?.Invoke(this, EventArgs.Empty);
            return IsSignedIn ? new(null) : new("Your saved session could not be restored. Please sign in with your account password.");
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<SignInOutcome> StartLocalModeAsync(string businessName, string calendar = "BS")
    {
        if (_localProvider is null)
        {
            return new("Offline local mode is available in the installed app.");
        }

        await _initLock.WaitAsync();
        try
        {
            var name = string.IsNullOrWhiteSpace(businessName) ? "My Business" : businessName.Trim();
            await RestoreLocalModeUnlockedAsync(new CreateCompanyRequest(name, Calendar: calendar));
            await _settings.SetAsync(LocalModeKey, "1");
            if (CurrentCompany is not null)
            {
                await _settings.SetAsync(LastCompanyKey, CurrentCompany.CompanyId.ToString());
            }

            IsInitialized = true;
        }
        finally
        {
            _initLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return new(null);
    }

    public async Task ReturnToLocalModeAsync()
    {
        if (_localProvider is null)
        {
            return;
        }

        await _initLock.WaitAsync();
        try
        {
            // No "signed out" state in between: the screen that asked stays open.
            _api.SetTokens(null);
            await _api.ClearStoredTokensAsync();
            await _settings.SetAsync(CachedMeKey, null);
            if (_deviceUnlock is not null)
            {
                await _deviceUnlock.ForgetAsync();
            }

            CurrentCompany = null;
            await RestoreLocalModeUnlockedAsync();
            await _settings.SetAsync(LocalModeKey, "1");
        }
        finally
        {
            _initLock.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task RestoreSavedSessionAsync()
    {
        if (await _tokens.LoadAsync() is not { } saved)
        {
            // If the user previously chose Offline Local Mode, restore it seamlessly without asking to sign in.
            if (await ShouldRestoreLocalModeAsync())
            {
                await RestoreLocalModeUnlockedAsync();
                await _settings.SetAsync(LocalModeKey, "1");
                return;
            }

            IsLocked = false;
            if (_deviceUnlock is not null)
            {
                await _deviceUnlock.ForgetAsync();
            }
            return;
        }

        _api.SetTokens(saved);
        await LoadProfileAsync(allowCached: true);
        if (IsSignedIn)
        {
            IsLocked = false;
        }
        else
        {
            _api.SetTokens(null);
        }
    }

    private async Task<bool> ShouldRestoreLocalModeAsync()
    {
        if (_localProvider is null)
        {
            return false;
        }

        if (await _settings.GetAsync(LocalModeKey) == "1")
        {
            return true;
        }

        // The standalone APK saved the selected company but could omit the local-mode preference.
        return Guid.TryParse(await _settings.GetAsync(LastCompanyKey), out var companyId)
            && await _localProvider.HasSavedCompanyAsync(companyId);
    }

    private async Task RestoreLocalModeUnlockedAsync(CreateCompanyRequest? firstCompany = null)
    {
        var provider = _localProvider ?? throw new InvalidOperationException("Offline local mode is unavailable.");
        await NotifyUserChangedAsync(provider.LocalUserId);
        var companies = await provider.ListCompaniesAsync();
        if (companies.Count == 0 && firstCompany is not null)
        {
            await provider.CreateCompanyAsync(firstCompany);
            companies = await provider.ListCompaniesAsync();
        }

        IsLocalMode = true;
        IsOffline = false;
        IsLocked = false;
        Me = new MeResponse(provider.LocalUserId, string.Empty, "Offline User", companies);
        CurrentCompany = await PreferredCompanyAsync(companies);
    }

    private async Task<CompanySummary?> PreferredCompanyAsync(IReadOnlyList<CompanySummary> companies, Guid? current = null)
    {
        var wanted = current ?? (Guid.TryParse(await _settings.GetAsync(LastCompanyKey), out var id) ? id : (Guid?)null);
        return SelectPreferredCompany(companies, wanted);
    }

    private static CompanySummary? SelectPreferredCompany(IReadOnlyList<CompanySummary> companies, Guid? wanted) =>
        companies.Count == 0 ? null : companies.FirstOrDefault(c => c.CompanyId == wanted) ?? companies[0];

    private async Task NotifyUserChangedAsync(Guid? userId)
    {
        foreach (var listener in _listeners)
        {
            await listener.OnUserChangedAsync(userId);
        }
    }

    public async Task<SignInOutcome> RegisterAsync(string displayName, string email, string password, string? returnUrl, string? phone = null)
    {
        phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        if (phone is not null)
        {
            // Ask first, so a taken number does not leave an account without it.
            var check = await _api.PhoneAvailableAsync(phone);
            if (!check.Ok)
            {
                return new(check.Error);
            }

            if (check.Value is { Valid: false })
            {
                return new("Enter a valid phone number.");
            }

            if (check.Value is { Available: false })
            {
                return new("This phone number is already used by another account.");
            }
        }

        var register = await _api.RegisterAsync(email.Trim(), password);
        if (!register.Ok)
        {
            return new(register.Error);
        }

        var login = await _api.LoginAsync(email.Trim(), password);
        if (!login.Ok)
        {
            return new(login.Error);
        }

        await _api.SendAsync<bool>(HttpMethod.Put, "/api/me", new UpdateMeRequest(displayName.Trim(), phone));
        return await CompleteSignInAsync(returnUrl, "Account created, but your profile couldn't be loaded. Please sign in.");
    }

    private async Task<SignInOutcome> CompleteSignInAsync(string? returnUrl, string profileError)
    {
        var login = _api.Current;
        if (login is null || !await LoadProfileAsync(allowCached: false) || login != _api.Current || Me is not { } profile)
        {
            // A failed profile fetch must not leave a usable login behind or cancel a newer login.
            if (login is not null) _api.TryEndSession(login);
            return new(profileError);
        }

        IsLocked = false;
        IsLocalMode = false;
        await _settings.SetAsync(LocalModeKey, null);
        if (_deviceUnlock is not null && !await _deviceUnlock.IsEnabledForAsync(profile.UserId))
        {
            // A different account must explicitly opt in on this device after its own sign-in.
            await _deviceUnlock.ForgetAsync();
        }

        if (login != _api.Current) return new(profileError);
        var navigated = await _api.SaveCurrentTokensAsync(returnUrl);
        Changed?.Invoke(this, EventArgs.Empty);
        return new(null, navigated);
    }

    public Task SignOutAsync() => ClearSessionAsync(clearStoredTokens: true);

    public async Task SelectCompanyAsync(Guid companyId)
    {
        CurrentCompany = Me?.Companies.FirstOrDefault(c => c.CompanyId == companyId) ?? CurrentCompany;
        await _settings.SetAsync(LastCompanyKey, CurrentCompany?.CompanyId.ToString());
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ForgetCompanyAsync(Guid userId, Guid companyId)
    {
        if (IsLocalMode || Me is not { } profile || profile.UserId != userId
            || !profile.Companies.Any(c => c.CompanyId == companyId))
        {
            return;
        }

        // The 403 is authoritative even if the network fails before another profile request.
        Me = profile with { Companies = profile.Companies.Where(c => c.CompanyId != companyId).ToList() };
        if (CurrentCompany?.CompanyId == companyId)
        {
            CurrentCompany = Me.Companies.Count > 0 ? Me.Companies[0] : null;
        }

        await _settings.SetAsync(CachedMeKey, JsonSerializer.Serialize(Me, RudhraLekhaApi.Json));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshAsync()
    {
        if (Me is not { } profile) return;

        if (IsLocalMode && _localProvider is not null)
        {
            var companies = await _localProvider.ListCompaniesAsync();
            if (!IsLocalMode || !ReferenceEquals(profile, Me)) return;
            Me = profile with { Companies = companies };
            var wanted = CurrentCompany?.CompanyId;
            CurrentCompany = SelectPreferredCompany(companies, wanted);
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        await LoadProfileAsync(allowCached: true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool Can(string permission) =>
        CurrentCompany is { } company && company.Permissions.Contains(permission, StringComparer.Ordinal)
        // A view-only business (D35) offers no changes. The server refuses them whatever a screen shows.
        && (Permission.AllowedWhenReadOnly(permission) || !company.IsReadOnly(DateTime.UtcNow));

    /// <summary>Loads /api/me. Returns false if there is no profile (signed out).</summary>
    private async Task<bool> LoadProfileAsync(bool allowCached)
    {
        if (_api.Current is not { } session) return false;
        var previous = Me;
        // Revocation replaces the profile within the same session. Discard any older reply.
        bool IsCurrent() => session == _api.Current && ReferenceEquals(previous, Me);

        var response = await _api.GetAsync<MeResponse>("/api/me");
        if (!IsCurrent()) return false;
        var offline = response.IsNetworkError && allowCached;
        if (!response.Ok && !offline)
        {
            // A rejected refresh already signed out via OnSessionExpired. Only clear here for a separate 401.
            if (response.StatusCode == 401 && _api.HasTokens)
            {
                await ClearSessionAsync(clearStoredTokens: true);
            }

            return false;
        }

        var profile = offline ? await CachedProfileAsync() : response.Value;
        if (profile?.Companies is null || profile.UserId == Guid.Empty
            || profile.Companies.Any(c => c?.Permissions is null || c.CompanyId == Guid.Empty))
        {
            return false;
        }

        var selected = await PreferredCompanyAsync(profile.Companies, CurrentCompany?.CompanyId);
        if (!IsCurrent()) return false;
        Me = profile;
        CurrentCompany = selected;
        IsOffline = offline;
        if (!offline)
        {
            await _settings.SetAsync(CachedMeKey, JsonSerializer.Serialize(profile, RudhraLekhaApi.Json));
        }

        if (previous?.UserId != profile.UserId && session == _api.Current)
        {
            await NotifyUserChangedAsync(profile.UserId);
        }

        return true;
    }

    private async Task<MeResponse?> CachedProfileAsync()
    {
        if (await _settings.GetAsync(CachedMeKey) is not { } json) return null;
        try
        {
            return JsonSerializer.Deserialize<MeResponse>(json, RudhraLekhaApi.Json);
        }
        catch (JsonException)
        {
            // A later online start can replace a damaged profile using the still-valid saved credentials.
            return null;
        }
    }

    private async Task ClearSessionAsync(bool clearStoredTokens)
    {
        var wasSignedIn = Me is not null;
        Me = null;
        IsLocked = false;
        IsLocalMode = false;
        CurrentCompany = null;
        IsOffline = false;
        _api.SetTokens(null);
        await _settings.SetAsync(CachedMeKey, null);
        await _settings.SetAsync(LastCompanyKey, null);
        await _settings.SetAsync(LocalModeKey, null);

        if (wasSignedIn)
        {
            await NotifyUserChangedAsync(null);
        }

        Changed?.Invoke(this, EventArgs.Empty);

        if (clearStoredTokens)
        {
            if (_deviceUnlock is not null)
            {
                await _deviceUnlock.ForgetAsync();
            }
            await _api.ClearStoredTokensAsync();
        }
    }
}
