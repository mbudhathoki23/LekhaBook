using RudhraLekha.App.Services;
using RudhraLekha.Client;
using RudhraLekha.Data.Sqlite;
using RudhraLekha.Offline;
using RudhraLekha.UI;
using RudhraLekha.UI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace RudhraLekha.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
            });

        builder.Services.AddMauiBlazorWebView();

        // Shared UI + device implementations (offline-first host).
        builder.Services.AddRudhraLekhaUI();
        builder.Services.AddSingleton<IPlatformInfo, MauiPlatformInfo>();
        builder.Services.AddSingleton<IDocumentCapture, MauiDocumentCapture>();
        builder.Services.AddSingleton<ILanguageService, DeviceLanguageService>();
#if ANDROID
        builder.Services.AddSingleton<IPrintService, AndroidPrintService>();
#elif IOS
        builder.Services.AddSingleton<IPrintService, ApplePrintService>();
#endif

        // Sign-in: one user per app install, so the session is a singleton. Tokens live in SecureStorage.
        builder.Services.AddRudhraLekhaClient(ApiEndpoint.BaseAddress, perUserScope: false);
        builder.Services.AddSingleton<IDeviceUnlock, DeviceUnlock>();
        builder.Services.AddSingleton<ITokenStore, SecureTokenStore>();
        builder.Services.AddSingleton<ILocalSettings, PreferencesSettings>();

        // Real server-reachability connectivity monitor (probes /health and fails fast when server is unreachable).
        builder.Services.AddSingleton<INetworkMonitor, MauiNetworkMonitor>();
        builder.Services.AddHttpClient(ServerConnectivity.ProbeClient, c =>
        {
            c.BaseAddress = ApiEndpoint.BaseAddress;
            c.Timeout = TimeSpan.FromSeconds(4);
        }).AddHttpMessageHandler(sp => new ActiveServerHandler(sp.GetRequiredService<IApiServers>()));
        builder.Services.AddSingleton(sp =>
        {
            var connectivity = new ServerConnectivity(
                sp.GetRequiredService<INetworkMonitor>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<ServerConnectivity>>());
            // A different server may answer differently: ask it now instead of waiting for the next probe.
            sp.GetRequiredService<IApiServers>().Changed += (_, _) => _ = connectivity.CheckAsync(force: true);
            return connectivity;
        });
        builder.Services.AddSingleton<IConnectivityService>(sp => sp.GetRequiredService<ServerConnectivity>());
        builder.Services.AddHttpClient("rudhralekha-api")
            .AddHttpMessageHandler(sp => new ActiveServerHandler(sp.GetRequiredService<IApiServers>()))
            .AddHttpMessageHandler(sp => new OfflineGate(sp.GetRequiredService<ServerConnectivity>()));

        // Device database: one file per signed-in user (plus a dedicated Offline Local Mode database),
        // opened and migrated automatically on sign-in or Offline Local Mode start.
        var databases = new UserDatabaseFactory(FileSystem.AppDataDirectory);
        var filesRoot = Path.Combine(FileSystem.AppDataDirectory, "attachments");
        var localStore = new LocalBooksStore(databases, filesRoot);

        builder.Services.AddSingleton(databases);
        builder.Services.AddSingleton<IDbContextFactory<SqliteDbContext>>(databases);
        builder.Services.AddSingleton(localStore);
        builder.Services.AddSingleton<IUserChangeListener, DeviceDatabaseOpener>();
        builder.Services.AddSingleton<ILocalSessionProvider, DeviceLocalSessionProvider>();

        // Full offline-first sync engine + SQLite services supporting both Offline Local Mode and Online-Synced Mode.
        builder.Services.AddSingleton<ISyncService, DeviceSyncEngine>();
        builder.Services.AddSingleton<IDataService, SqliteDataService>();
        builder.Services.AddSingleton<ICompanyApi, HybridCompanyService>();
        builder.Services.AddSingleton<IBookExtrasApi, SqliteBookExtrasService>();
        builder.Services.AddSingleton<IInvoiceService, SqliteInvoiceService>();
        builder.Services.AddSingleton<IStockService, SqliteStockService>();
        builder.Services.AddSingleton<IAttachmentService, SqliteAttachmentService>();
        builder.Services.AddSingleton<IBackupService, LocalBackupService>();
        builder.Services.AddSingleton<IOfflineUpgradeService>(sp => new OfflineUpgradeService(
            databases,
            filesRoot,
            sp.GetRequiredService<ISessionService>(),
            sp.GetRequiredService<CompanyApi>(),
            sp.GetRequiredService<ApiAttachmentService>(),
            sp.GetRequiredService<ISyncService>()));

#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }
}
