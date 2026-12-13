using Microsoft.EntityFrameworkCore;
using Npgsql;
using RudhraLekha.Data.Postgres;

namespace RudhraLekha.Api;

internal static class DatabaseDeployment
{
    public static async Task<int> RunAsync(bool applyMigrations)
    {
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("ConnectionStrings__LekhaBook") ?? "");
            if (!string.Equals(connection.Database, "lekhabook", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("Expected the configured lekhabook database.");
                return 1;
            }

            var services = new ServiceCollection().AddRudhraLekhaPostgres(connection.ConnectionString);
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var books = scope.ServiceProvider.GetRequiredService<PostgresDbContext>().Database;
            var identity = scope.ServiceProvider.GetRequiredService<AuthDbContext>().Database;

            await books.OpenConnectionAsync();
            await books.CloseConnectionAsync();
            Console.WriteLine("PostgreSQL accepted the application credentials.");
            if (applyMigrations)
            {
                await books.MigrateAsync();
                await identity.MigrateAsync();
                Console.WriteLine("Applied the bookkeeping and Identity migrations.");
            }

            var booksPending = (await books.GetPendingMigrationsAsync()).Count();
            var identityPending = (await identity.GetPendingMigrationsAsync()).Count();
            Console.WriteLine($"Pending migrations: bookkeeping {booksPending}, Identity {identityPending}.");
            return applyMigrations && (booksPending != 0 || identityPending != 0) ? 1 : 0;
        }
        catch (Exception failure)
        {
            // Connection errors and migration errors can include credentials or stored data. Emit only their category.
            var cause = failure.GetBaseException();
            var reason = cause is PostgresException postgres ? $"PostgreSQL SQLSTATE {postgres.SqlState}" : cause.GetType().Name;
            Console.Error.WriteLine($"Database preparation failed ({reason}).");
            return 1;
        }
    }
}
