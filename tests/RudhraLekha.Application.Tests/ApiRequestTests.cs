using System.Net;
using System.Net.Http.Json;
using RudhraLekha.Client;
using RudhraLekha.Contracts;

namespace RudhraLekha.Application.Tests;

/// <summary>Deterministic refresh and retry races with an in-process HTTP handler. No real accounts or network.</summary>
public sealed partial class ApiRequestTests
{
    [Fact]
    public async Task Two_rejected_refreshes_expire_the_session_once()
    {
        var reply = PendingReply();
        var calls = 0;
        var client = Client(_ =>
        {
            calls++;
            return reply.Task;
        });
        var expired = 0;
        client.SessionExpired += (_, _) => expired++;

        var first = client.RefreshAsync();
        var second = client.RefreshAsync();
        reply.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Assert.False(await first);
        Assert.False(await second);
        Assert.Equal(1, calls);
        Assert.Equal(1, expired);
        Assert.False(client.HasTokens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_reply_cannot_restore_a_signed_out_session_or_replace_a_new_one(bool signOut)
    {
        var reply = PendingReply();
        var store = new MemoryStore();
        var client = Client(_ => reply.Task, store);
        var pending = client.RefreshAsync();
        client.SetTokens(signOut ? null : Tokens("another-user"));
        reply.SetResult(RefreshReply());

        Assert.False(await pending);
        Assert.Null(store.Updated);
        Assert.Equal(!signOut, client.HasTokens);
    }

    [Fact]
    public async Task Rejection_from_a_previous_session_does_not_sign_out_the_new_user()
    {
        var reply = PendingReply();
        var client = Client(_ => reply.Task);
        var expired = 0;
        client.SessionExpired += (_, _) => expired++;
        var pending = client.RefreshAsync();
        client.SetTokens(Tokens("new-user"));
        reply.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Assert.False(await pending);
        Assert.True(client.HasTokens);
        Assert.Equal(0, expired);
    }

    [Fact]
    public async Task Late_unauthorized_response_uses_the_already_refreshed_token()
    {
        var slow = PendingReply();
        var refreshes = 0;
        var client = Client(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/refresh")
            {
                refreshes++;
                return Task.FromResult(RefreshReply());
            }

            if (request.Headers.Authorization?.Parameter == "renewed")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return request.RequestUri.AbsolutePath == "/slow"
                ? slow.Task
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });

        var delayed = client.GetAsync<bool>("/slow");
        Assert.True((await client.GetAsync<bool>("/fast")).Ok);
        slow.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Assert.True((await delayed).Ok);
        Assert.Equal(1, refreshes);
    }

    [Fact]
    public async Task An_in_flight_write_is_never_retried_as_a_different_user()
    {
        var reply = PendingReply();
        var calls = 0;
        var client = Client(_ =>
        {
            calls++;
            return calls == 1 ? reply.Task : Task.FromResult(calls == 2
                ? RefreshReply() : new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var pending = client.SendAsync<bool>(HttpMethod.Post, "/entries", new { amount = 10 });
        client.SetTokens(Tokens("different"));
        reply.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Assert.False((await pending).Ok);
        Assert.Equal(1, calls);
        Assert.True(client.HasTokens);
    }

    [Fact]
    public async Task A_non_seekable_multipart_upload_retries_with_all_bytes_after_refresh()
    {
        var bodies = new List<byte[]>();
        var client = Client(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/refresh") return RefreshReply();
            using var target = new MemoryStream();
            await request.Content!.CopyToAsync(target);
            bodies.Add(target.ToArray());
            return new HttpResponseMessage(bodies.Count == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.NoContent);
        });

        using var file = new ReadOnceStream([1, 2, 3, 4]);
        var result = await new CompanyApi(client).UploadLogoAsync(Guid.CreateVersion7(), file, "logo.png", "image/png");

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, bodies.Count);
        Assert.True(bodies[0].Length > 4);
        Assert.Equal(bodies[0], bodies[1]);
    }

    [Fact]
    public async Task An_oversized_non_seekable_logo_is_rejected_before_sending()
    {
        var client = Client(_ => throw new InvalidOperationException("A too-large file should not be sent."));
        using var file = new ReadOnceStream(new byte[UploadRules.MaxLogoBytes + 1]);
        var result = await new CompanyApi(client).UploadLogoAsync(Guid.CreateVersion7(), file, "logo.png", "image/png");
        Assert.False(result.Ok);
        Assert.Equal(413, result.StatusCode);
    }

    [Fact]
    public async Task An_unauthorized_retry_is_returned_after_exactly_two_sends()
    {
        var calls = 0;
        var client = Client(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/refresh") return Task.FromResult(RefreshReply());
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });

        var result = await client.GetFileAsync("/protected");
        Assert.Equal(401, result.StatusCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task File_retry_returns_the_download_name_and_bytes_and_refreshes_only_once()
    {
        var refreshes = 0;
        var client = Client(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/refresh")
            {
                refreshes++;
                return Task.FromResult(RefreshReply());
            }

            if (request.Headers.Authorization?.Parameter != "renewed")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

            var content = new ByteArrayContent([1, 3, 5]);
            content.Headers.ContentDisposition = new("attachment") { FileNameStar = "bill.pdf" };
            content.Headers.ContentType = new("application/pdf");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var file = await client.GetFileAsync("/bill");
        Assert.True(file.Ok, file.Error);
        Assert.Equal("bill.pdf", file.Value!.FileName);
        Assert.Equal("application/pdf", file.Value.ContentType);
        Assert.Equal(new byte[] { 1, 3, 5 }, file.Value.Content);
        Assert.Equal(1, refreshes);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"detail\":42}")]
    [InlineData("{\"errors\":{\"file\":[42]}}")]
    public async Task Unexpected_problem_shapes_return_the_status_fallback(string text)
    {
        var client = Client(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(text),
        }));
        var result = await client.GetAsync<bool>("/missing");
        Assert.Equal(404, result.StatusCode);
        Assert.Equal("Not found.", result.Error);
    }

    [Theory]
    [InlineData("", "r", 60)]
    [InlineData("a", null, 60)]
    [InlineData("a", "r", 0)]
    [InlineData("a", "r", long.MaxValue)]
    public async Task Malformed_sign_in_cannot_create_a_session(string? accessToken, string? refreshToken, long expiresIn)
    {
        var client = Client(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { accessToken, refreshToken, expiresIn }),
        }));
        client.SetTokens(null);

        var login = await client.LoginAsync("example@example.test", "test");

        Assert.False(login.Ok);
        Assert.Null(login.Value);
        Assert.False(client.HasTokens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_login_reply_cannot_reverse_a_later_sign_out_or_replace_another_user(bool signOut)
    {
        var reply = PendingReply();
        var client = Client(_ => reply.Task);
        client.SetTokens(null);

        var pending = client.LoginAsync("first@example.test", "test");
        client.SetTokens(signOut ? null : Tokens("other-user"));
        reply.SetResult(RefreshReply());

        Assert.False((await pending).Ok);
        Assert.Equal(!signOut, client.HasTokens);
    }

    [Fact]
    public async Task Incomplete_refresh_does_not_replace_a_working_token_or_retry_the_request()
    {
        var store = new MemoryStore();
        var sends = 0;
        var client = Client(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/refresh")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { }) });
            }

            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }, store);

        var result = await client.GetAsync<bool>("/settings");

        Assert.Equal(502, result.StatusCode);
        Assert.Equal(1, sends);
        Assert.Null(store.Updated);
        Assert.True(client.HasTokens);
    }

    private static ApiTokens Tokens(string value) => new(value, "test-refresh", DateTime.UtcNow.AddHours(1));

    private static TaskCompletionSource<HttpResponseMessage> PendingReply() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Oversize_imports_are_refused_before_a_request_is_sent(bool seekable)
    {
        var requests = 0;
        var client = Client(_ =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });
        var bytes = new byte[ImportLimits.MaxFileBytes + 1];
        using var stream = seekable ? new MemoryStream(bytes) : new ReadOnceStream(bytes);
        var result = await new ImportApi(client).ReadFileAsync(Guid.CreateVersion7(), stream, "ledger.csv");
        Assert.Equal(413, result.StatusCode);
        Assert.Equal(0, requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_retry_sends_the_same_remaining_bytes_and_leaves_the_stream_open(bool seekable)
    {
        var bodies = new List<string>();
        var company = Guid.CreateVersion7();
        var client = Client(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/refresh") return RefreshReply();
            Assert.Equal($"/api/companies/{company}/import/preview", request.RequestUri.AbsolutePath);
            using var target = new MemoryStream();
            await request.Content!.CopyToAsync(target);
            bodies.Add(System.Text.Encoding.UTF8.GetString(target.ToArray()));
            return bodies.Count == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ImportFileDto("csv", [])) };
        });

        var bytes = "ignore,date,party,amount"u8.ToArray();
        using var file = seekable ? new MemoryStream(bytes) { Position = 7 } : new ReadOnceStream(bytes[7..]);
        var result = await new ImportApi(client).ReadFileAsync(company, file, "ledger.csv");

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
        Assert.Contains("date,party,amount", bodies[0]);
        Assert.DoesNotContain("ignore,", bodies[0]);
        Assert.True(file.CanRead);
    }

    private static HttpResponseMessage RefreshReply() => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { tokenType = "Bearer", accessToken = "renewed", expiresIn = 3600, refreshToken = "test" }),
    };

    private static RudhraLekhaApi Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler, MemoryStore? store = null)
    {
        var http = new HttpClient(new Handler(handler)) { BaseAddress = new Uri("https://test.invalid/") };
        var client = new RudhraLekhaApi(http, store ?? new MemoryStore(), TimeProvider.System);
        client.SetTokens(Tokens("first"));
        return client;
    }

    private sealed class ReadOnceStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class MemoryStore : ITokenStore
    {
        public ApiTokens? Updated { get; private set; }
        public Task<ApiTokens?> LoadAsync() => Task.FromResult(Updated);
        public Task<bool> SaveAsync(ApiTokens tokens, string? returnUrl) => Task.FromResult(false);
        public Task UpdateAsync(ApiTokens tokens)
        {
            Updated = tokens;
            return Task.CompletedTask;
        }
        public Task ClearAsync() => Task.CompletedTask;
    }
}
