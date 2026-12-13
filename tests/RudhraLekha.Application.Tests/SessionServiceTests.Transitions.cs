using System.Net;
using RudhraLekha.Client;
using RudhraLekha.Contracts;

namespace RudhraLekha.Application.Tests;

public sealed partial class SessionServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Local_refresh_cannot_replace_a_later_sign_out_or_online_profile(bool signOut)
    {
        var company = new CompanySummary(Guid.CreateVersion7(), "Local shop", "Owner", []);
        var local = new SavedLocalCompany(company);
        var (session, _, _) = Build(request => request.RequestUri!.AbsolutePath == "/api/auth/login"
            ? LoginReply() : Json(Me), local: local);
        await session.StartLocalModeAsync(company.Name);
        var pending = new TaskCompletionSource<IReadOnlyList<CompanySummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        local.Pending = pending.Task;

        var refresh = session.RefreshAsync();
        if (signOut)
        {
            await session.SignOutAsync();
        }
        else
        {
            Assert.True((await session.SignInAsync(Me.Email, "test", null)).Ok);
        }

        pending.SetResult([company]);
        await refresh;

        Assert.False(session.IsLocalMode);
        Assert.Equal(signOut ? null : Me.UserId, session.Me?.UserId);
        Assert.Equal(signOut ? null : Me.Companies.Single().CompanyId, session.CurrentCompany?.CompanyId);
    }

    [Fact]
    public async Task A_profile_read_before_revocation_cannot_restore_the_revoked_company()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var http = new HttpClient(new FakeHandler(_ => ++requests == 1 ? Task.FromResult(Json(Me)) : pending.Task))
        {
            BaseAddress = new Uri("https://example.test"),
        };
        var store = new MemoryTokenStore { Saved = Tokens() };
        var settings = new MemorySettings();
        var session = new SessionService(new RudhraLekhaApi(http, store, TimeProvider.System), store, settings, []);
        await session.InitializeAsync();

        var refresh = session.RefreshAsync();
        Assert.Equal(2, requests);
        await session.ForgetCompanyAsync(Me.UserId, Me.Companies.Single().CompanyId);
        pending.SetResult(Json(Me));
        await refresh;

        Assert.Null(session.CurrentCompany);
        Assert.Empty(session.Me!.Companies);
        Assert.DoesNotContain(Me.Companies.Single().CompanyId.ToString(), settings.Values["session.me"]);
    }

    [Fact]
    public async Task Failed_profile_load_does_not_leave_the_client_signed_in()
    {
        using var http = new HttpClient(new FakeHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/auth/login" ? LoginReply() : new HttpResponseMessage(HttpStatusCode.BadGateway))))
        {
            BaseAddress = new Uri("https://example.test"),
        };
        var store = new MemoryTokenStore();
        var api = new RudhraLekhaApi(http, store, TimeProvider.System);
        var session = new SessionService(api, store, new MemorySettings(), []);

        var result = await session.SignInAsync(Me.Email, "test", null);

        Assert.False(result.Ok);
        Assert.False(session.IsSignedIn);
        Assert.Null(store.Saved);
        Assert.False(api.HasTokens);
    }

    private static HttpResponseMessage LoginReply() =>
        Json(new { accessToken = "example", refreshToken = "refresh", expiresIn = 3600 });
}
