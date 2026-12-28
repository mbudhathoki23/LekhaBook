using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

internal sealed class FakeSession(bool isLocalMode = false, string role = "Owner", string calendar = "BS") : ISessionService
{
    private Guid _userId = Guid.CreateVersion7();

    public int RefreshCalls { get; private set; }
    public bool IsInitialized => true;
    public bool IsSignedIn { get; private set; } = true;
    public bool IsOffline => false;
    public bool IsLocalMode => isLocalMode;
    public MeResponse Me => new(_userId, "owner@example.test", "Owner", [CurrentCompany]);
    public CompanySummary CurrentCompany { get; private set; } = new(Guid.CreateVersion7(), "Himalaya Traders", role, [], calendar);
    public string UserName => "Owner";
    public string CompanyName => CurrentCompany.Name;

    public event EventHandler? Changed;

    public Task RefreshAsync()
    {
        RefreshCalls++;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public Task<SignInOutcome> SignInAsync(string email, string password, string? returnUrl,
        string? twoFactorCode = null, string? recoveryCode = null) => throw new NotSupportedException();
    public Task<SignInOutcome> RegisterAsync(string displayName, string email, string password,
        string? returnUrl, string? phone = null) => throw new NotSupportedException();
    public Task SignOutAsync()
    {
        IsSignedIn = false;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }


    public void SwitchUser()
    {
        _userId = Guid.CreateVersion7();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task SelectCompanyAsync(Guid companyId)
    {
        CurrentCompany = CurrentCompany with { CompanyId = companyId };
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public bool HasLocalBooks { get; init; }
    public bool OpenedLocalBooks { get; private set; }
    public Task<bool> HasLocalBooksAsync() => Task.FromResult(HasLocalBooks);
    public Task<SignInOutcome> OpenLocalBooksAsync()
    {
        OpenedLocalBooks = true;
        return Task.FromResult(new SignInOutcome(null));
    }

    /// <summary>Permissions this user lacks; everything else is allowed.</summary>
    public HashSet<string> Denied { get; } = [];

    public bool Can(string permission) => !Denied.Contains(permission);
}
