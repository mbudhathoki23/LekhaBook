using System.Reflection;
using System.Text.Json;
using RudhraLekha.Client;
using RudhraLekha.Data.Sqlite;

namespace RudhraLekha.App.Services;

/// <summary>
/// Where the app finds RudhraLekha.Api. A release build gets the production address from the project file;
/// -p:ApiBaseUrl=https://api.yourdomain.com/ replaces it.
/// For a test server on the local network: -p:ApiBaseUrl=http://192.168.1.20:5050/ (see the project file).
/// </summary>
public static class ApiEndpoint
{
    public static Uri BaseAddress { get; } = ResolveBaseAddress();

    private static Uri ResolveBaseAddress()
    {
        var configured = typeof(ApiEndpoint).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "RudhraLekha.ApiBaseUrl")?.Value;
        if (!string.IsNullOrWhiteSpace(configured) && Uri.TryCreate(configured, UriKind.Absolute, out var uri))
        {
            return uri;
        }
#if DEBUG
        // Development: the API runs on this PC with the "http" profile. The Android emulator reaches the
        // host PC at 10.0.2.2 (allowed for plain HTTP by Platforms/Android/Resources/xml/network_security_config.xml).
        return DeviceInfo.Current.Platform == DevicePlatform.Android
            ? new Uri("http://10.0.2.2:5050/")
            : new Uri("http://localhost:5050/");
#else
        // No server is configured: an address that resolves nowhere, so nothing is ever sent to a stranger.
        return new Uri("https://api.lekhabooks.invalid/");
#endif
    }
}

/// <summary>Tokens in the platform's secure store (Android Keystore, iOS Keychain, Windows DPAPI).</summary>
public sealed class SecureTokenStore : ITokenStore
{
    private const string Key = "lekhabook.tokens";

    public async Task<ApiTokens?> LoadAsync()
    {
        try
        {
            return await SecureStorage.Default.GetAsync(Key) is { } json ? JsonSerializer.Deserialize<ApiTokens>(json) : null;
        }
        catch (Exception)
        {
            // Unreadable (e.g. app reinstalled and the key was lost): treat as signed out.
            try
            {
                SecureStorage.Default.Remove(Key);
            }
            catch (Exception)
            {
                // The store itself is unavailable; nothing more to clean up.
            }

            return null;
        }
    }

    public async Task<bool> SaveAsync(ApiTokens tokens, string? returnUrl)
    {
        await SecureStorage.Default.SetAsync(Key, JsonSerializer.Serialize(tokens));
        return false; // the caller navigates
    }

    public Task UpdateAsync(ApiTokens tokens) => SecureStorage.Default.SetAsync(Key, JsonSerializer.Serialize(tokens));

    public Task ClearAsync()
    {
        SecureStorage.Default.Remove(Key);
        return Task.CompletedTask;
    }
}

public sealed class PreferencesSettings : ILocalSettings
{
    public Task<string?> GetAsync(string key) => Task.FromResult(Preferences.Default.Get<string?>(key, null));

    public Task SetAsync(string key, string? value)
    {
        if (value is null)
        {
            Preferences.Default.Remove(key);
        }
        else
        {
            Preferences.Default.Set(key, value);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Opens the signed-in user's own device database (AGENT_PLAN § 6.4).</summary>
public sealed class DeviceDatabaseOpener(UserDatabaseFactory databases) : IUserChangeListener
{
    public Task OnUserChangedAsync(Guid? userId) => Task.Run(() => databases.OpenForUser(userId));
}
