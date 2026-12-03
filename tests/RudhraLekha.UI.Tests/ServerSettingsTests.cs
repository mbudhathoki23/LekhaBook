using System.Net;
using System.Resources;
using RudhraLekha.Client;
using RudhraLekha.UI.Localization;
using RudhraLekha.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace RudhraLekha.UI.Tests;

/// <summary>The settings password, the list of servers, and the check that a server runs (D38).</summary>
public sealed class ServerSettingsTests
{
    private static readonly Uri Configured = new("https://api.lekhabooks.test/");

    private sealed class Memory : ILocalSettings
    {
        public Dictionary<string, string?> Values { get; } = [];

        public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));

        public Task SetAsync(string key, string? value)
        {
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add(request.RequestUri!);
            return Task.FromResult(answer(request));
        }
    }

    [Fact]
    public async Task The_password_is_kept_as_a_salted_hash_and_unlocks_the_settings()
    {
        var store = new Memory();
        var settings = new SettingsLock(store, new Clock());

        Assert.False(await settings.HasPasswordAsync());
        Assert.Equal(SettingsLockResult.TooShort, await settings.CreateAsync("abc"));
        Assert.Equal(SettingsLockResult.Ok, await settings.CreateAsync("correct horse"));

        Assert.DoesNotContain("correct horse", store.Values["settings.lock"]);
        Assert.StartsWith("v1.", store.Values["settings.lock"]);
        Assert.True(settings.IsUnlocked);

        settings.Lock();
        Assert.False(settings.IsUnlocked);
        Assert.Equal(SettingsLockResult.WrongPassword, await settings.UnlockAsync("wrong one"));
        Assert.False(settings.IsUnlocked);
        Assert.Equal(SettingsLockResult.Ok, await settings.UnlockAsync("correct horse"));
        Assert.True(settings.IsUnlocked);

        // A new instance (an app restart) reads the same password back.
        var restarted = new SettingsLock(store, new Clock());
        Assert.True(await restarted.HasPasswordAsync());
        Assert.Equal(SettingsLockResult.Ok, await restarted.UnlockAsync("correct horse"));
    }

    [Fact]
    public async Task The_unlock_runs_out_after_five_minutes_unless_the_user_keeps_working()
    {
        var clock = new Clock();
        var settings = new SettingsLock(new Memory(), clock);
        await settings.CreateAsync("correct horse");

        clock.Now += TimeSpan.FromMinutes(4);
        Assert.True(settings.IsUnlocked);
        settings.Touch();
        clock.Now += TimeSpan.FromMinutes(4);
        Assert.True(settings.IsUnlocked);
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.False(settings.IsUnlocked);
    }

    [Fact]
    public async Task Too_many_wrong_tries_lock_the_password_out_even_after_a_restart()
    {
        var store = new Memory();
        var clock = new Clock();
        var settings = new SettingsLock(store, clock);
        await settings.CreateAsync("correct horse");
        settings.Lock();

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(SettingsLockResult.WrongPassword, await settings.UnlockAsync("nope nope"));
        }

        Assert.Equal(SettingsLockResult.LockedOut, await settings.UnlockAsync("nope nope"));
        Assert.True(settings.LockedOutFor > TimeSpan.Zero);

        // The right password does not help while waiting, and the wait survives a restart.
        var restarted = new SettingsLock(store, clock);
        await restarted.HasPasswordAsync();
        Assert.Equal(SettingsLockResult.LockedOut, await restarted.UnlockAsync("correct horse"));

        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(SettingsLockResult.Ok, await restarted.UnlockAsync("correct horse"));
    }

    [Fact]
    public async Task Changing_the_password_needs_the_old_one_and_reset_forgets_it()
    {
        var store = new Memory();
        var settings = new SettingsLock(store, new Clock());
        await settings.CreateAsync("correct horse");

        Assert.Equal(SettingsLockResult.WrongPassword, await settings.ChangeAsync("not it", "battery staple"));
        Assert.Equal(SettingsLockResult.TooShort, await settings.ChangeAsync("correct horse", "x"));
        Assert.Equal(SettingsLockResult.Ok, await settings.ChangeAsync("correct horse", "battery staple"));
        settings.Lock();
        Assert.Equal(SettingsLockResult.WrongPassword, await settings.UnlockAsync("correct horse"));
        Assert.Equal(SettingsLockResult.Ok, await settings.UnlockAsync("battery staple"));

        await settings.ResetAsync();
        Assert.False(settings.IsUnlocked);
        Assert.False(await settings.HasPasswordAsync());
        Assert.Equal(SettingsLockResult.Ok, await new SettingsLock(store, new Clock()).CreateAsync("fresh start"));
    }

    [Theory]
    [InlineData("https://api.example.com", "https://api.example.com/")]
    [InlineData("https://api.example.com/v1", "https://api.example.com/v1/")]
    [InlineData("http://localhost:5050", "http://localhost:5050/")]
    [InlineData("http://10.0.2.2:5050/", "http://10.0.2.2:5050/")]
    [InlineData("http://192.168.1.20:5050/", "http://192.168.1.20:5050/")]
    [InlineData("http://172.20.0.5/", "http://172.20.0.5/")]
    public void A_safe_address_is_accepted_and_ends_with_a_slash(string typed, string expected)
    {
        Assert.Equal(ApiServerError.None, ApiServers.Validate(typed, out var uri));
        Assert.Equal(expected, uri!.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("api.example.com")]
    [InlineData("ftp://api.example.com/")]
    [InlineData("https://user:secret@api.example.com/")]
    [InlineData("https://api.example.com/?x=1")]
    public void An_unusable_address_is_refused(string typed) =>
        Assert.Equal(ApiServerError.InvalidAddress, ApiServers.Validate(typed, out _));

    [Theory]
    [InlineData("http://api.example.com/")]
    [InlineData("http://8.8.8.8/")]
    [InlineData("http://172.32.0.1/")]
    public void Sign_in_tokens_never_go_over_plain_http_to_the_internet(string typed) =>
        Assert.Equal(ApiServerError.NeedsHttps, ApiServers.Validate(typed, out _));

    [Fact]
    public async Task Servers_are_listed_with_the_default_first_and_the_choice_is_remembered()
    {
        var store = new Memory();
        var servers = new ApiServers(Configured, store, canEdit: true);
        var changes = 0;
        servers.Changed += (_, _) => changes++;

        Assert.Equal(ApiServerError.None, await servers.AddAsync("Office", "http://192.168.1.20:5050"));
        Assert.Equal(ApiServerError.Duplicate, await servers.AddAsync("Again", "http://192.168.1.20:5050/"));
        Assert.Equal(ApiServerError.NameRequired, await servers.AddAsync("  ", "https://api.example.com/"));
        Assert.Equal(["default", servers.Servers[1].Id], servers.Servers.Select(s => s.Id));
        Assert.Equal(Configured, servers.Active.Address);

        Assert.Equal(ApiServerError.None, await servers.SetActiveAsync(servers.Servers[1].Id));
        Assert.Equal("Office", servers.Active.Name);

        var restarted = new ApiServers(Configured, store, canEdit: true);
        await restarted.InitializeAsync();
        Assert.Equal("Office", restarted.Active.Name);
        Assert.Equal(2, restarted.Servers.Count);

        // Removing the one in use goes back to the default.
        Assert.Equal(ApiServerError.None, await restarted.RemoveAsync(restarted.Active.Id));
        Assert.Equal(ApiServers.BuiltInId, restarted.Active.Id);
        Assert.Equal(ApiServerError.Unknown, await restarted.RemoveAsync(ApiServers.BuiltInId));
        Assert.True(changes >= 2);
    }

    [Fact]
    public async Task A_saved_address_that_was_edited_by_hand_to_something_unsafe_is_dropped()
    {
        var store = new Memory();
        store.Values["api.servers"] = """[{"Id":"evil","Name":"Evil","Address":"http://evil.example.com/"},{"Id":"ok","Name":"Ok","Address":"https://ok.example.com/"}]""";
        store.Values["api.active"] = "evil";

        var servers = new ApiServers(Configured, store, canEdit: true);
        await servers.InitializeAsync();

        Assert.Equal(["default", "ok"], servers.Servers.Select(s => s.Id));
        Assert.Equal(ApiServers.BuiltInId, servers.Active.Id);
    }

    [Fact]
    public async Task The_web_host_cannot_add_or_switch_servers()
    {
        var servers = new ApiServers(Configured, new Memory(), canEdit: false);

        Assert.Equal(ApiServerError.NotEditable, await servers.AddAsync("X", "https://other.example.com/"));
        Assert.Equal(ApiServerError.NotEditable, await servers.SetActiveAsync("default"));
        Assert.Single(servers.Servers);
    }

    [Theory]
    [InlineData("https://api.lekhabooks.test/api/me", "https://office.example.com/api/me")]
    [InlineData("https://api.lekhabooks.test/health?x=1", "https://office.example.com/health?x=1")]
    public async Task Calls_go_to_the_server_in_use(string asked, string sent)
    {
        var servers = new ApiServers(Configured, new Memory(), canEdit: true);
        await servers.AddAsync("Office", "https://office.example.com/");
        await servers.SetActiveAsync(servers.Servers[1].Id);
        var reply = new Reply(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new ActiveServerHandler(servers) { InnerHandler = reply });

        await client.GetAsync(asked);

        Assert.Equal(sent, reply.Seen.Single().ToString());
    }

    [Fact]
    public async Task Calls_stay_on_the_default_server_when_it_is_the_one_in_use()
    {
        var servers = new ApiServers(Configured, new Memory(), canEdit: true);
        var reply = new Reply(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new ActiveServerHandler(servers) { InnerHandler = reply }) { BaseAddress = Configured };

        await client.GetAsync("api/me");

        Assert.Equal("https://api.lekhabooks.test/api/me", reply.Seen.Single().ToString());
    }

    private static ApiChecker Checker(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var services = new ServiceCollection();
        services.AddHttpClient(ApiChecker.ClientName).ConfigurePrimaryHttpMessageHandler(() => new Reply(answer));
        return new ApiChecker(services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>(), TimeProvider.System);
    }

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code);

    private static readonly ApiServer Server = new("default", "Default", Configured, IsBuiltIn: true);

    [Fact]
    public async Task A_healthy_server_is_running_and_its_protected_routes_ask_for_sign_in()
    {
        var checker = Checker(r => Status(r.RequestUri!.AbsolutePath.StartsWith("/health") ? HttpStatusCode.OK : HttpStatusCode.Unauthorized));

        var report = await checker.CheckAsync(Server);

        Assert.True(report.IsRunning);
        Assert.True(report.AllOk);
        Assert.Equal(["/health", "/health/ready", "/api/auth/manage/info", "/api/me"],
            report.Results.Take(4).Select(r => r.Path));
        Assert.Equal(ApiCheckIssue.NeedsSignIn, report.Results.Single(r => r.Path == "/api/me").Issue);
        Assert.All(report.Results, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task A_server_whose_database_is_behind_is_running_but_not_all_well()
    {
        var checker = Checker(r => Status(r.RequestUri!.AbsolutePath switch
        {
            "/health" => HttpStatusCode.OK,
            "/health/ready" => HttpStatusCode.ServiceUnavailable,
            _ => HttpStatusCode.Unauthorized,
        }));

        var report = await checker.CheckAsync(Server);

        Assert.True(report.IsRunning);
        Assert.False(report.AllOk);
        var ready = report.Results.Single(r => r.Path == "/health/ready");
        Assert.Equal((ApiCheckState.Degraded, ApiCheckIssue.NotReady), (ready.State, ready.Issue));
    }

    [Fact]
    public async Task A_missing_route_means_the_server_runs_a_different_version()
    {
        var checker = Checker(r => Status(r.RequestUri!.AbsolutePath == "/api/billing/status"
            ? HttpStatusCode.NotFound
            : r.RequestUri.AbsolutePath.StartsWith("/health") ? HttpStatusCode.OK : HttpStatusCode.Unauthorized));

        var report = await checker.CheckAsync(Server);

        Assert.True(report.IsRunning);
        Assert.Equal(ApiCheckIssue.RouteMissing, report.Results.Single(r => r.Path == "/api/billing/status").Issue);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_not_running()
    {
        var checker = Checker(_ => throw new HttpRequestException("no route to host"));

        var report = await checker.CheckAsync(Server);

        Assert.False(report.IsRunning);
        Assert.All(report.Results, r => Assert.Equal(ApiCheckIssue.Unreachable, r.Issue));
    }

    [Fact]
    public void Every_check_result_and_error_has_a_text_in_every_language()
    {
        var resources = new ResourceManager(typeof(SharedResource));
        var keys = Enum.GetValues<ApiCheckIssue>().Where(i => i != ApiCheckIssue.None).Select(i => "Server.Issue." + i)
            .Concat(Enum.GetValues<ApiServerError>().Where(e => e is not (ApiServerError.None or ApiServerError.NotEditable))
                .Select(e => "Server.Err." + e));

        foreach (var code in Languages.Supported.Select(l => l.Code))
        {
            var culture = Languages.CultureFor(code);
            foreach (var key in keys)
            {
                Assert.False(string.IsNullOrWhiteSpace(resources.GetString(key, culture)), $"{code}: {key}");
            }
        }
    }
}
