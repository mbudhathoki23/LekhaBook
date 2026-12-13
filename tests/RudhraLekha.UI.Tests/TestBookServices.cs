using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.Client;
using RudhraLekha.UI.Services;

namespace RudhraLekha.UI.Tests;

internal static class TestBookServices
{
    public static void AddTestBooks(this IServiceCollection services, FakeSession session, HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test.invalid/") };
        var api = new RudhraLekhaApi(http, new MemoryTokens(), TimeProvider.System);
        services.AddRudhraLekhaUI();
        services.AddSingleton<ISessionService>(session);
        services.AddSingleton<IBookExtrasApi>(new BookExtrasApi(api));
        services.AddSingleton<IDataService>(new ApiDataService(api));
        services.AddSingleton<ICompanyApi>(new CompanyApi(api));
        services.AddSingleton<IImportService>(new ImportApi(api));
    }

    private sealed class MemoryTokens : ITokenStore
    {
        public Task<ApiTokens?> LoadAsync() => Task.FromResult<ApiTokens?>(null);
        public Task<bool> SaveAsync(ApiTokens tokens, string? returnUrl) => Task.FromResult(false);
        public Task UpdateAsync(ApiTokens tokens) => Task.CompletedTask;
        public Task ClearAsync() => Task.CompletedTask;
    }
}
