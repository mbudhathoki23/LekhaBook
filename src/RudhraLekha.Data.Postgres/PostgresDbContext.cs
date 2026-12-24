using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Postgres;

/// <summary>Server database: the shared model plus server-only sync bookkeeping.</summary>
public sealed class PostgresDbContext(DbContextOptions<PostgresDbContext> options) : RudhraLekhaDbContext(options)
{
    public DbSet<CompanySyncState> CompanySyncStates => Set<CompanySyncState>();

    public DbSet<CompanyMember> CompanyMembers => Set<CompanyMember>();

    public DbSet<Invitation> Invitations => Set<Invitation>();

    public DbSet<ReportShareLink> ReportShareLinks => Set<ReportShareLink>();

    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // The company lock already hands out each number once. Provisional copies on devices have none.
        modelBuilder.Entity<Invoice>().HasIndex(x => new { x.CompanyId, x.Kind, x.FiscalYear, x.Sequence }).IsUnique();

        modelBuilder.Entity<CompanySyncState>(e =>
        {
            e.ToTable("CompanySyncStates");
            e.HasKey(x => x.CompanyId);
        });

        modelBuilder.Entity<CompanyMember>(e =>
        {
            e.ToTable("CompanyMembers");
            e.HasKey(x => x.Id);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.PrimitiveCollection(x => x.CustomPermissions); // text[] on PostgreSQL
            e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.CompanyId, x.UserId }).IsUnique();
            e.HasIndex(x => x.UserId);
            // Exactly one Owner per company.
            e.HasIndex(x => x.CompanyId).IsUnique().HasFilter("\"Role\" = 'Owner'").HasDatabaseName("IX_CompanyMembers_OneOwner");
        });

        modelBuilder.Entity<Invitation>(e =>
        {
            e.ToTable("Invitations");
            e.HasKey(x => x.Id);
            e.Property(x => x.NormalizedEmail).HasMaxLength(256);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.CompanyId, x.NormalizedEmail });
        });

        modelBuilder.Entity<ReportShareLink>(e =>
        {
            e.ToTable("ReportShareLinks");
            e.HasKey(x => x.Id);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Account>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.CompanyId, x.AccountId });
        });

        modelBuilder.Entity<Subscription>(e =>
        {
            e.ToTable("Subscriptions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Plan).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.LastProvider).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.ProviderCustomerId).HasMaxLength(128);
            e.Property(x => x.ProviderSubscriptionId).HasMaxLength(128);
            e.HasIndex(x => x.UserId).IsUnique();
        });

        modelBuilder.Entity<PaymentTransaction>(e =>
        {
            e.ToTable("PaymentTransactions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Plan).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Provider).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Currency).HasMaxLength(8);
            e.Property(x => x.TransactionRef).HasMaxLength(100);
            e.Property(x => x.ProviderRef).HasMaxLength(PaymentTransaction.ProviderRefMaxLength);
            e.Property(x => x.FailureReason).HasMaxLength(500);
            e.HasOne<Subscription>().WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.TransactionRef).IsUnique();
            e.HasIndex(x => new { x.UserId, x.CreatedAtUtc });
        });
    }
}

/// <summary>
/// Per-company version counter. A push takes this row with SELECT … FOR UPDATE inside its
/// transaction, so versions become visible in commit order and pulls never skip a row (AGENT_PLAN § 6.2).
/// </summary>
public sealed class CompanySyncState
{
    public Guid CompanyId { get; set; }

    public long LastVersion { get; set; }
}

public static class PostgresServiceCollectionExtensions
{
    /// <summary>Registers the books context and the Identity context on the same database.</summary>
    public static IServiceCollection AddRudhraLekhaPostgres(this IServiceCollection services, string connectionString) =>
        services.AddRudhraLekhaPostgres(_ => connectionString);

    /// <summary>
    /// Same, but the connection string is resolved when a context is first created, so configuration
    /// added late (tests, hosting overrides) is honoured.
    /// </summary>
    public static IServiceCollection AddRudhraLekhaPostgres(this IServiceCollection services, Func<IServiceProvider, string> connectionString) =>
        services
            .AddDbContext<PostgresDbContext>((sp, o) => o.UseNpgsql(connectionString(sp)))
            .AddDbContext<AuthDbContext>((sp, o) => o.UseNpgsql(
                connectionString(sp), n => n.MigrationsHistoryTable(AuthDbContext.MigrationsHistoryTable)));
}

/// <summary>
/// Used by `dotnet ef migrations add`. Creating migrations doesn't connect; `database update`
/// uses the LEKHABOOK_PG environment variable.
/// </summary>
public sealed class PostgresDesignTimeFactory : IDesignTimeDbContextFactory<PostgresDbContext>
{
    public PostgresDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("LEKHABOOK_PG")
            ?? "Host=localhost;Database=lekhabook;Username=lekhabook";
        var options = new DbContextOptionsBuilder<PostgresDbContext>().UseNpgsql(connectionString).Options;
        return new PostgresDbContext(options);
    }
}
