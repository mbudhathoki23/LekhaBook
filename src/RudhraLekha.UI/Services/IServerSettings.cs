namespace RudhraLekha.UI.Services;

// Server connection settings (D38): which RudhraLekha.Api the app talks to, a check that it runs, and the
// password that guards both. The UI depends on these interfaces only; RudhraLekha.Client implements them.

/// <summary>An API address the app can use. The built-in one comes from the host's configuration.</summary>
public sealed record ApiServer(string Id, string Name, Uri Address, bool IsBuiltIn);

public enum ApiServerError
{
    None,
    NameRequired,
    InvalidAddress,
    NeedsHttps,
    Duplicate,
    TooMany,
    NotEditable,
    Unknown,
}

/// <summary>
/// The list of servers and the one in use. Only the installed app can add or switch servers: a web host
/// makes the calls from its own machine, so letting a browser user choose the address would let them aim it.
/// </summary>
public interface IApiServers
{
    /// <summary>False on the web host: the list is just the configured server.</summary>
    bool CanEdit { get; }

    IReadOnlyList<ApiServer> Servers { get; }

    ApiServer Active { get; }

    event EventHandler? Changed;

    Task InitializeAsync();

    Task<ApiServerError> AddAsync(string name, string address);

    Task<ApiServerError> RemoveAsync(string id);

    /// <summary>Makes a server the one the app talks to. The caller signs the user out first.</summary>
    Task<ApiServerError> SetActiveAsync(string id);
}

public enum ApiCheckState
{
    Ok,

    /// <summary>Answers, but something is wrong (for example the database is not ready).</summary>
    Degraded,

    Failed,
}

public enum ApiCheckIssue
{
    None,
    NeedsSignIn,
    Timeout,
    Unreachable,
    NotReady,
    RouteMissing,
    ServerError,
    RateLimited,
    Unexpected,
}

/// <summary>One call made to the server: what was asked, what came back, how long it took.</summary>
public sealed record ApiCheckResult(string Method, string Path, int? StatusCode, long Milliseconds, ApiCheckState State, ApiCheckIssue Issue);

public sealed record ApiCheckReport(ApiServer Server, DateTime CheckedAtUtc, IReadOnlyList<ApiCheckResult> Results)
{
    /// <summary>The server answers its health call: the API process is running.</summary>
    public bool IsRunning => Results.Count > 0 && Results[0].State != ApiCheckState.Failed;

    public bool AllOk => Results.All(r => r.State == ApiCheckState.Ok);
}

/// <summary>Calls several endpoints of a server, without signing in, and says which ones work.</summary>
public interface IApiChecker
{
    Task<ApiCheckReport> CheckAsync(ApiServer server, CancellationToken cancellationToken = default);
}

public enum SettingsLockResult
{
    Ok,
    WrongPassword,
    LockedOut,
    TooShort,
    AlreadySet,
    NotSet,
}

/// <summary>
/// A password kept on this device that guards the server settings. It is not the account password and the server
/// does not know it; it only stops someone using the phone from pointing the app at another server.
/// </summary>
public interface ISettingsLock
{
    const int MinLength = 6;

    bool IsUnlocked { get; }

    /// <summary>Zero unless too many wrong passwords were tried.</summary>
    TimeSpan LockedOutFor { get; }

    Task<bool> HasPasswordAsync();

    Task<SettingsLockResult> CreateAsync(string password);

    Task<SettingsLockResult> UnlockAsync(string password);

    Task<SettingsLockResult> ChangeAsync(string current, string next);

    /// <summary>Keeps the unlock going while the user is working.</summary>
    void Touch();

    void Lock();

    /// <summary>Forgets the password. Only for sign-out: signing out is what proves the user may start again.</summary>
    Task ResetAsync();
}
