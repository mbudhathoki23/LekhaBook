using RudhraLekha.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace RudhraLekha.Client;

public static class ClientServiceCollectionExtensions
{
    /// <summary>
    /// Registers the API client and session. <paramref name="perUserScope"/> must be true on the web host
    /// (one session per browser circuit); the MAUI app has one user, so it uses singletons.
    /// The host registers <see cref="ITokenStore"/> and <see cref="ILocalSettings"/> with the same lifetime.
    /// </summary>
    public static IServiceCollection AddRudhraLekhaClient(this IServiceCollection services, Uri apiBaseAddress, bool perUserScope)
    {
        services.AddHttpClient("rudhralekha-api", c =>
        {
            c.BaseAddress = apiBaseAddress;
            c.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            // All clients use explicit bearer tokens. A pooled handler must never share Identity
            // cookies (including pending two-factor cookies) between web users or devices.
            UseCookies = false,
        });
        // Server check: no sign-in, no cookies, no redirects, and a short wait. Its address is set per call.
        services.AddHttpClient(ApiChecker.ClientName, c => c.Timeout = TimeSpan.FromSeconds(6))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(TimeProvider.System);

        Func<IServiceProvider, RudhraLekhaApi> api = sp => new RudhraLekhaApi(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("rudhralekha-api"),
            sp.GetRequiredService<ITokenStore>(),
            sp.GetRequiredService<TimeProvider>());

        if (perUserScope)
        {
            services.AddScoped<IAccountSecurity, AccountSecurity>();
            services.AddScoped<IDeviceUnlock, UnsupportedDeviceUnlock>();
            services.AddScoped<IOfflineUpgradeService, UnsupportedOfflineUpgradeService>();
            services.AddScoped<IBackupService, UnsupportedBackupService>();
            services.AddScoped<IThemeService, LocalThemeService>();
            services.AddScoped(api);
            services.AddScoped<SessionService>();
            services.AddScoped<ISessionService>(sp => sp.GetRequiredService<SessionService>());
            services.AddScoped<CompanyApi>();
            services.AddScoped<ICompanyApi>(sp => sp.GetRequiredService<CompanyApi>());
            services.AddScoped<ApiDataService>();
            services.AddScoped<IDataService>(sp => sp.GetRequiredService<ApiDataService>());
            services.AddScoped<ApiAttachmentService>();
            services.AddScoped<IAttachmentService>(sp => sp.GetRequiredService<ApiAttachmentService>());
            services.AddScoped<IReportLinkApi, ReportLinkApi>();
            services.AddScoped<IInvoiceService, InvoiceApi>();
            services.AddScoped<IStockService, StockApi>();
            services.AddScoped<BookExtrasApi>();
            services.AddScoped<IBookExtrasApi>(sp => sp.GetRequiredService<BookExtrasApi>());
            services.AddScoped<IImportService, ImportApi>();
            services.AddScoped<IBillingApi, BillingApi>();
            // The browser user cannot change the address the web host calls, so the list is only the configured server.
            services.AddScoped<IApiServers>(sp => new ApiServers(apiBaseAddress, sp.GetRequiredService<ILocalSettings>(), canEdit: false));
            services.AddScoped<ISettingsLock>(sp => new SettingsLock(sp.GetRequiredService<ILocalSettings>(), sp.GetRequiredService<TimeProvider>()));
            services.AddScoped<IApiChecker, ApiChecker>();
        }
        else
        {
            services.AddSingleton<IAccountSecurity, AccountSecurity>();
            services.AddSingleton<IDeviceUnlock, UnsupportedDeviceUnlock>();
            services.AddSingleton<IOfflineUpgradeService, UnsupportedOfflineUpgradeService>();
            services.AddSingleton<IBackupService, UnsupportedBackupService>();
            services.AddSingleton<IThemeService, LocalThemeService>();
            services.AddSingleton(api);
            services.AddSingleton<SessionService>();
            services.AddSingleton<ISessionService>(sp => sp.GetRequiredService<SessionService>());
            services.AddSingleton<CompanyApi>();
            services.AddSingleton<ICompanyApi>(sp => sp.GetRequiredService<CompanyApi>());
            services.AddSingleton<ApiDataService>();
            services.AddSingleton<IDataService>(sp => sp.GetRequiredService<ApiDataService>());
            services.AddSingleton<ApiAttachmentService>();
            services.AddSingleton<IAttachmentService>(sp => sp.GetRequiredService<ApiAttachmentService>());
            services.AddSingleton<IReportLinkApi, ReportLinkApi>();
            services.AddSingleton<IInvoiceService, InvoiceApi>();
            services.AddSingleton<IStockService, StockApi>();
            services.AddSingleton<BookExtrasApi>();
            services.AddSingleton<IBookExtrasApi>(sp => sp.GetRequiredService<BookExtrasApi>());
            services.AddSingleton<IImportService, ImportApi>();
            services.AddSingleton<IBillingApi, BillingApi>();
            services.AddSingleton<IApiServers>(sp => new ApiServers(apiBaseAddress, sp.GetRequiredService<ILocalSettings>(), canEdit: true));
            services.AddSingleton<ISettingsLock>(sp => new SettingsLock(sp.GetRequiredService<ILocalSettings>(), sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IApiChecker, ApiChecker>();
        }

        return services;
    }
}
