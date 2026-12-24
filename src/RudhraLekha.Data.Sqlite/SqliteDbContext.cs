using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Data.Sqlite;

/// <summary>Device database: the shared model plus device-only sync tables.</summary>
public sealed class SqliteDbContext(DbContextOptions<SqliteDbContext> options) : RudhraLekhaDbContext(options)
{
    /// <summary>Bound to this context when it opens. The active sign-in can change during an operation.</summary>
    internal Guid? OwnerId { get; init; }

    internal bool IsOwnedBy(Guid userId) => OwnerId is null || OwnerId == userId;

    public DbSet<OutboxItem> Outbox => Set<OutboxItem>();

    public DbSet<LocalAttachmentFile> LocalAttachmentFiles => Set<LocalAttachmentFile>();

    public DbSet<SyncCheckpoint> SyncCheckpoints => Set<SyncCheckpoint>();

    /// <summary>Remove the revoked company's rows in reverse dependency order on a fresh device context.</summary>
    public async Task<(List<string> Receipts, string? LogoKey)> DeleteCompanyCacheAsync(Guid companyId, CancellationToken ct = default)
    {
        await using var transaction = await Database.BeginTransactionAsync(ct);
        var logoKey = await Companies.Where(c => c.Id == companyId).Select(c => c.LogoStorageKey).SingleOrDefaultAsync(ct);
        var attachmentIds = Attachments.Where(a => a.CompanyId == companyId).Select(a => a.Id);
        var files = LocalAttachmentFiles.Where(f => attachmentIds.Contains(f.AttachmentId));
        var paths = await files.Select(f => f.LocalPath).ToListAsync(ct);
        await files.ExecuteDeleteAsync(ct);
        await Outbox.Where(o => o.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await Attachments.Where(a => a.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await Transactions.Where(t => t.CompanyId == companyId).ExecuteDeleteAsync(ct);
        var invoiceIds = Invoices.Where(i => i.CompanyId == companyId).Select(i => i.Id);
        await Set<InvoiceLine>().Where(l => invoiceIds.Contains(l.InvoiceId)).ExecuteDeleteAsync(ct);
        await Invoices.Where(i => i.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await Products.Where(p => p.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await Accounts.Where(a => a.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await PartyCategories.Where(c => c.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await AuditLogs.Where(a => a.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await SyncCheckpoints.Where(s => s.CompanyId == companyId).ExecuteDeleteAsync(ct);
        await Companies.Where(c => c.Id == companyId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return (paths, logoKey);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<OutboxItem>(e =>
        {
            e.ToTable("Outbox");
            e.HasKey(x => x.Id);
            e.Property(x => x.EntityType).HasMaxLength(64);
            e.Property(x => x.Operation).HasMaxLength(16);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasIndex(x => new { x.CompanyId, x.Id });
        });

        modelBuilder.Entity<LocalAttachmentFile>(e =>
        {
            e.ToTable("LocalAttachmentFiles");
            e.HasKey(x => x.AttachmentId);
            e.Property(x => x.LocalPath).HasMaxLength(500);
            e.Property(x => x.UploadStatus).HasConversion<string>().HasMaxLength(16);
        });

        modelBuilder.Entity<SyncCheckpoint>(e =>
        {
            e.ToTable("SyncCheckpoints");
            e.HasKey(x => x.CompanyId);
        });
    }
}

/// <summary>
/// A local change waiting to be pushed. Written in the same local transaction as the change itself
/// (AGENT_PLAN § 6.2). Id order is push order.
/// </summary>
public sealed class OutboxItem
{
    // Transient. Queue numbers start again in each user's database on a shared device.
    internal Guid? ClaimedByUserId { get; set; }

    public long Id { get; set; }

    public Guid CompanyId { get; set; }

    public required string EntityType { get; set; }

    public Guid EntityId { get; set; }

    /// <summary>Create, Update or Void (see PushItem, D17).</summary>
    public required string Operation { get; set; }

    public required string PayloadJson { get; set; }

    /// <summary>Server version the change was based on, for conflict detection.</summary>
    public long BaseVersion { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }

    public (string Type, Guid Id) RecordKey() => (SyncEntityType.RowType(EntityType), EntityId);
}

public enum UploadStatus
{
    Pending,
    Uploading,
    Uploaded,
    Failed,
}

/// <summary>Where an attachment's file is on this device, and whether it has been uploaded.</summary>
public sealed class LocalAttachmentFile
{
    public Guid AttachmentId { get; set; }

    public required string LocalPath { get; set; }

    public UploadStatus UploadStatus { get; set; } = UploadStatus.Pending;
}

/// <summary>Highest server version this device has pulled for a company.</summary>
public sealed class SyncCheckpoint
{
    public Guid CompanyId { get; set; }

    public long LastPulledVersion { get; set; }
}

/// <summary>
/// One device database per signed-in user (<c>lekhabook_{userId}.db</c>), so two people sharing a phone
/// never see each other's books (AGENT_PLAN § 6.4). Blazor components outlive a unit of work, so each
/// operation creates and disposes its own context.
/// </summary>
public sealed class UserDatabaseFactory(string directory) : IDbContextFactory<SqliteDbContext>
{
    /// <summary>Fixed user id for the device's Offline Local Mode database (no online account required).</summary>
    public static readonly Guid LocalOfflineUserId = new("00000000-0000-7000-8000-000000000001");

    private readonly Lock _gate = new();
    private sealed record OpenDatabase(Guid UserId, DbContextOptions<SqliteDbContext> Options)
    {
        public SqliteDbContext Create() => new(Options) { OwnerId = UserId };
    }

    private volatile OpenDatabase? _current;

    public string DirectoryPath => directory;

    public Guid? UserId => _current?.UserId;

    public static string FileName(Guid userId) => $"lekhabook_{userId:N}.db";

    public string FilePathFor(Guid userId) => Path.Combine(directory, FileName(userId));

    public bool DatabaseExists(Guid userId) => File.Exists(FilePathFor(userId));

    /// <summary>Switches to <paramref name="userId"/>'s database (creating or upgrading it), or closes it when null.</summary>
    public void OpenForUser(Guid? userId)
    {
        lock (_gate)
        {
            _current = null;
            if (userId is not { } id)
            {
                return;
            }

            Directory.CreateDirectory(directory);
            var next = new OpenDatabase(id, BuildOptions(id));
            using var db = next.Create();
            db.Database.Migrate();
            _current = next;
        }
    }

    /// <summary>Opens a short-lived context for a specific user during offline migration.</summary>
    public SqliteDbContext CreateDbContextForUser(Guid userId)
    {
        Directory.CreateDirectory(directory);
        var db = new OpenDatabase(userId, BuildOptions(userId)).Create();
        try
        {
            db.Database.Migrate();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public SqliteDbContext CreateDbContext() =>
        _current?.Create() ?? throw new InvalidOperationException("No user is signed in, so there is no device database.");

    private DbContextOptions<SqliteDbContext> BuildOptions(Guid userId) =>
        new DbContextOptionsBuilder<SqliteDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = FilePathFor(userId) }.ToString())
            .Options;
}

/// <summary>Used by `dotnet ef migrations add`; doesn't need a real database.</summary>
public sealed class SqliteDesignTimeFactory : IDesignTimeDbContextFactory<SqliteDbContext>
{
    public SqliteDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteDbContext>().UseSqlite("Data Source=lekhabook-design.db").Options);
}
