namespace RudhraLekha.UI.Services;

/// <summary>Identify the books active when a dialog, file read or download started.</summary>
internal readonly record struct SessionSelection(Guid UserId, Guid? CompanyId, bool LocalMode)
{
    public static SessionSelection? Current(ISessionService session) =>
        session.IsSignedIn && !session.IsLocked && session.Me is { } profile
            ? new(profile.UserId, session.CurrentCompany?.CompanyId, session.IsLocalMode)
            : null;
}
