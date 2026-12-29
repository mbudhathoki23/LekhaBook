using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RudhraLekha.Client;
using RudhraLekha.Contracts;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Offline;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Api.IntegrationTests;

public sealed partial class DeviceSyncTests
{
    /// <summary>One installed app, over a cable that can be pulled.</summary>
    private sealed class Phone : IAsyncDisposable
    {
        private readonly Switch _connectivity = new();
        private readonly string _folder = Directory.CreateTempSubdirectory("lekhabook-phone-").FullName;

        public Cable Cable { get; } = new();

        public string[] ReceiptPaths => Directory.GetFiles(Path.Combine(_folder, "files"), "*", SearchOption.AllDirectories);

        public ApiFixture.UserClient User { get; private set; } = null!;

        /// <summary>The same user on another device: always online.</summary>
        public HttpClient Server => User.Http;

        public Guid CompanyId { get; private set; }

        public Guid Party { get; private set; }

        public Guid Cash { get; private set; }

        public UserDatabaseFactory Databases { get; private set; } = null!;

        public DeviceSyncEngine Engine { get; private set; } = null!;

        public ISessionService Session { get; private set; } = null!;

        public SqliteDataService Data { get; private set; } = null!;

        public SqliteInvoiceService Invoices { get; private set; } = null!;

        public SqliteStockService Stock { get; private set; } = null!;

        public SqliteBookExtrasService Extras { get; private set; } = null!;

        public SqliteAttachmentService Files { get; private set; } = null!;

        public LocalBackupService Backup { get; private set; } = null!;

        public HybridCompanyService Companies { get; private set; } = null!;

        public static async Task<Phone> ForNewCompanyAsync(ApiFixture api)
        {
            var (owner, companyId) = await api.NewCompanyAsync();
            var party = Guid.CreateVersion7();
            (await owner.Http.PostAsJsonAsync($"/api/companies/{companyId}/parties",
                new SavePartyRequest("Ram Store", "Customer", Id: party))).EnsureSuccessStatusCode();
            var phone = await SignedInAsync(api, owner, companyId);
            phone.Party = party;
            phone.Cash = (await phone.ServerGetAsync<List<MoneyAccountDto>>("accounts")).First(a => a.Type == "Cash").Id;
            return phone;
        }

        public static async Task<Phone> SignedInAsync(ApiFixture api, ApiFixture.UserClient user, Guid companyId)
        {
            var phone = new Phone { User = user, CompanyId = companyId };
            var databases = phone.Databases = new UserDatabaseFactory(phone._folder);
            var store = new LocalBooksStore(databases, Path.Combine(phone._folder, "files"));
            var tokens = new Tokens(new ApiTokens(user.Token.AccessToken, user.Token.RefreshToken, DateTime.UtcNow.AddMinutes(50)));
            var client = new RudhraLekhaApi(api.Factory.CreateDefaultClient(phone.Cable), tokens, TimeProvider.System);
            var session = new SessionService(client, tokens, new Settings(), [new Opener(databases)]);
            await session.InitializeAsync();
            await session.SelectCompanyAsync(companyId);
            phone.Session = session;

            var files = new ApiAttachmentService(client);
            phone.Engine = new DeviceSyncEngine(databases, store, session, phone._connectivity, client, new CompanyApi(client),
                files, NullLogger<DeviceSyncEngine>.Instance);
            phone.Data = new SqliteDataService(store, session, phone.Engine);
            phone.Invoices = new SqliteInvoiceService(store, session, phone.Engine);
            phone.Stock = new SqliteStockService(store, session);
            phone.Extras = new SqliteBookExtrasService(store, session, phone.Engine);
            phone.Backup = new LocalBackupService(store, session);
            phone.Companies = new HybridCompanyService(store, new CompanyApi(client), session, phone._connectivity, phone.Engine);
            phone.Files = new SqliteAttachmentService(store, files, session, phone._connectivity, phone.Engine);
            await phone.Engine.SyncNowAsync();
            return phone;
        }

        public void GoOffline() => (Cable.Pulled, _connectivity.IsOnline) = (true, false);

        public void GoOnline() => (Cable.Pulled, _connectivity.IsOnline) = (false, true);

        public async Task ReconnectAsync()
        {
            GoOnline();
            _connectivity.Notify();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Engine.WaitUntilIdleAsync(timeout.Token);
        }

        public async Task SyncAsync()
        {
            GoOnline();
            await Engine.SyncNowAsync();
        }

        /// <summary>Syncs, and runs <paramref name="change"/> while the upload is on its way to the server.</summary>
        public async Task WhilePushingAsync(Func<Task> change, string path = "/sync/push")
        {
            Cable.HoldPath = path;
            Cable.HoldPush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Cable.PushArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            GoOnline();
            var syncing = Engine.SyncNowAsync();
            try
            {
                await Cable.PushArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                _connectivity.IsOnline = false; // no new automatic sync until the delayed response arrives
                await change();
            }
            finally
            {
                _connectivity.IsOnline = true;
                Cable.HoldPush.SetResult();
                Cable.HoldPush = null;
                await syncing;
            }
        }

        public async Task<TransactionDto> AddAsync(string type, decimal amount, Guid from, Guid to)
        {
            var result = await Data.AddTransactionAsync(CompanyId,
                new CreateTransactionRequest(type, Today, amount, from, to, Id: Guid.CreateVersion7(), CheckForDuplicates: false));
            Assert.True(result.Ok, result.Error);
            return result.Value!;
        }

        public async Task<decimal> CashBalanceAsync() =>
            (await Data.GetMoneyAccountAsync(CompanyId, Cash)).Value!.Balance;

        public async Task<T> ServerGetAsync<T>(string path) =>
            (await Server.GetFromJsonAsync<T>($"/api/companies/{CompanyId}/{path}"))!;

        public Task<List<TransactionDto>> ServerEntriesAsync() => ServerGetAsync<List<TransactionDto>>("transactions");

        public ValueTask DisposeAsync()
        {
            Engine.Dispose();
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (IOException)
            {
                // A background sync may still hold the file; the temp folder is cleaned by the system.
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class Cable : DelegatingHandler
    {
        public bool Pulled { get; set; }

        public bool BlockUploads { get; set; }

        public bool BlockDownloads { get; set; }

        public Func<PullResponse>? PullOverride { get; set; }

        public bool DropUploadReply { get; set; }

        public bool DropPushReply { get; set; }

        public string HoldPath { get; set; } = "/sync/push";

        public TaskCompletionSource? HoldPush { get; set; }

        public TaskCompletionSource? PushArrived { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (Pulled || (BlockDownloads && path.EndsWith("/sync/pull", StringComparison.Ordinal))
                || (BlockUploads && request.Method == HttpMethod.Post && path.EndsWith("/attachments", StringComparison.Ordinal)))
            {
                throw new HttpRequestException("No connection.");
            }

            if (HoldPush is { } hold && request.Method == HttpMethod.Post && path.EndsWith(HoldPath, StringComparison.Ordinal))
            {
                PushArrived!.TrySetResult();
                await hold.Task;
            }

            if (PullOverride is not null && path.EndsWith("/sync/pull", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(PullOverride()) };
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (DropUploadReply && request.Method == HttpMethod.Post && path.EndsWith("/attachments", StringComparison.Ordinal))
            {
                DropUploadReply = false;
                response.EnsureSuccessStatusCode();
                response.Dispose();
                throw new HttpRequestException("Response lost after upload.");
            }

            if (DropPushReply && path.EndsWith("/sync/push", StringComparison.Ordinal))
            {
                DropPushReply = false;
                response.EnsureSuccessStatusCode();
                response.Dispose();
                throw new HttpRequestException("Response lost after push.");
            }

            return response;
        }
    }

    private sealed class Switch : IConnectivityService
    {
        public bool IsOnline { get; set; } = true;

        public event EventHandler<bool>? OnlineChanged;

        public void Notify() => OnlineChanged?.Invoke(this, IsOnline);
    }

    private sealed class Tokens(ApiTokens? saved) : ITokenStore
    {
        private ApiTokens? _tokens = saved;

        public Task<ApiTokens?> LoadAsync() => Task.FromResult(_tokens);

        public Task<bool> SaveAsync(ApiTokens tokens, string? returnUrl) => Task.FromResult(false);

        public Task UpdateAsync(ApiTokens tokens) => Task.FromResult(_tokens = tokens);

        public Task ClearAsync() => Task.FromResult(_tokens = null);
    }

    private sealed class Settings : ILocalSettings
    {
        private readonly Dictionary<string, string?> _values = [];

        public Task<string?> GetAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));

        public Task SetAsync(string key, string? value)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class Opener(UserDatabaseFactory databases) : IUserChangeListener
    {
        public Task OnUserChangedAsync(Guid? userId)
        {
            databases.OpenForUser(userId);
            return Task.CompletedTask;
        }
    }
}
