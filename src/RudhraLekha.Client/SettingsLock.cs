using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

/// <inheritdoc cref="ISettingsLock"/>
public sealed class SettingsLock(ILocalSettings settings, TimeProvider clock) : ISettingsLock
{
    private const string HashKey = "settings.lock";
    private const string TriesKey = "settings.lock.tries";
    private const int Iterations = 210_000;
    private const int FreeTries = 5;

    private static readonly TimeSpan OpenFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxLockout = TimeSpan.FromMinutes(15);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _loaded;
    private string? _hash;
    private int _failures;
    private DateTimeOffset _lockedUntil;
    private DateTimeOffset _openUntil;

    public bool IsUnlocked => _openUntil > clock.GetUtcNow();

    public TimeSpan LockedOutFor => _lockedUntil > clock.GetUtcNow() ? _lockedUntil - clock.GetUtcNow() : TimeSpan.Zero;

    public async Task<bool> HasPasswordAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await LoadAsync();
            return _hash is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SettingsLockResult> CreateAsync(string password)
    {
        await _gate.WaitAsync();
        try
        {
            await LoadAsync();
            if (_hash is not null)
            {
                return SettingsLockResult.AlreadySet;
            }

            if (!IsLongEnough(password))
            {
                return SettingsLockResult.TooShort;
            }

            await StoreAsync(await HashAsync(password));
            Open();
            return SettingsLockResult.Ok;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SettingsLockResult> UnlockAsync(string password)
    {
        await _gate.WaitAsync();
        try
        {
            await LoadAsync();
            var result = await CheckAsync(password);
            if (result == SettingsLockResult.Ok)
            {
                Open();
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SettingsLockResult> ChangeAsync(string current, string next)
    {
        await _gate.WaitAsync();
        try
        {
            await LoadAsync();
            var result = await CheckAsync(current);
            if (result != SettingsLockResult.Ok)
            {
                return result;
            }

            if (!IsLongEnough(next))
            {
                return SettingsLockResult.TooShort;
            }

            await StoreAsync(await HashAsync(next));
            Open();
            return SettingsLockResult.Ok;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Touch()
    {
        if (IsUnlocked)
        {
            Open();
        }
    }

    public void Lock() => _openUntil = DateTimeOffset.MinValue;

    public async Task ResetAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _hash = null;
            _failures = 0;
            _lockedUntil = DateTimeOffset.MinValue;
            _openUntil = DateTimeOffset.MinValue;
            _loaded = true;
            await settings.SetAsync(HashKey, null);
            await settings.SetAsync(TriesKey, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsLongEnough(string password) => password.Length >=ISettingsLock.MinLength;

    private void Open() => _openUntil = clock.GetUtcNow() + OpenFor;

    private async Task LoadAsync()
    {
        if (_loaded)
        {
            return;
        }

        _hash = await settings.GetAsync(HashKey);
        if (await settings.GetAsync(TriesKey) is { } tries && tries.Split(',') is [var count, var until]
            && int.TryParse(count, CultureInfo.InvariantCulture, out var failures)
            && long.TryParse(until, CultureInfo.InvariantCulture, out var untilSeconds))
        {
            _failures = failures;
            _lockedUntil = DateTimeOffset.FromUnixTimeSeconds(untilSeconds);
        }

        _loaded = true;
    }

    /// <summary>Counts a wrong try and, after a few, makes the user wait longer each time. Kept on the device so a restart does not reset it.</summary>
    private async Task<SettingsLockResult> CheckAsync(string password)
    {
        if (_hash is null)
        {
            return SettingsLockResult.NotSet;
        }

        if (LockedOutFor > TimeSpan.Zero)
        {
            return SettingsLockResult.LockedOut;
        }

        if (await VerifyAsync(password, _hash))
        {
            if (_failures != 0)
            {
                _failures = 0;
                await settings.SetAsync(TriesKey, null);
            }

            return SettingsLockResult.Ok;
        }

        _failures++;
        if (_failures >= FreeTries)
        {
            var wait = TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Min(_failures - FreeTries, 10)));
            _lockedUntil = clock.GetUtcNow() + (wait > MaxLockout ? MaxLockout : wait);
        }

        await settings.SetAsync(TriesKey,
            string.Create(CultureInfo.InvariantCulture, $"{_failures},{_lockedUntil.ToUnixTimeSeconds()}"));
        return LockedOutFor > TimeSpan.Zero ? SettingsLockResult.LockedOut : SettingsLockResult.WrongPassword;
    }

    private async Task StoreAsync(string hash)
    {
        _hash = hash;
        _failures = 0;
        _lockedUntil = DateTimeOffset.MinValue;
        await settings.SetAsync(HashKey, hash);
        await settings.SetAsync(TriesKey, null);
    }

    // "v1.<iterations>.<salt>.<hash>", PBKDF2 with SHA-256. Only a salted hash is kept, never the password.
    private static Task<string> HashAsync(string password) => Task.Run(() =>
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"v1.{Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    });

    private static Task<bool> VerifyAsync(string password, string stored) => Task.Run(() =>
    {
        var parts = stored.Split('.');
        if (parts is not ["v1", var iterations, var salt, var hash] || !int.TryParse(iterations, CultureInfo.InvariantCulture, out var count))
        {
            return false;
        }

        try
        {
            var expected = Convert.FromBase64String(hash);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Convert.FromBase64String(salt), count,
                HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    });
}
