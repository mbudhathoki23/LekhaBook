using Microsoft.EntityFrameworkCore;
using Npgsql;
using RudhraLekha.Data.Postgres;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

// REST has always recorded only name and type on head creation. Device sync records the full account.
internal enum CategoryAudit { Summary, FullAccount }

internal enum WriteStatus
{
    Created,
    Saved,

    /// <summary>Already applied (a retry): nothing was written.</summary>
    Replayed,
    Invalid,
    Forbidden,
    Conflict,
    PossibleDuplicate,
    NotFound,
}

/// <summary>What a write did, without saying how to report it: REST turns it into a status code, sync into an item result.</summary>
internal sealed record WriteResult(
    WriteStatus Status, SyncEntity? Row = null, string? Error = null, IReadOnlyDictionary<string, string[]>? Errors = null,
    IReadOnlyList<Transaction>? Duplicates = null)
{
    public bool Ok => Status is WriteStatus.Created or WriteStatus.Saved or WriteStatus.Replayed;

    /// <summary>Every row a document write changed, in the order they get their versions. Other writes change only <see cref="Row"/>.</summary>
    public IReadOnlyList<SyncEntity>? Rows { get; init; }

    public IReadOnlyList<SyncEntity>? ChangedRows => Status is WriteStatus.Created or WriteStatus.Saved
        ? Rows ?? [Row ?? throw new InvalidOperationException("A successful write must identify its changed row.")]
        : null;

    public static WriteResult Invalid(string field, string message) =>
        Invalid(new Dictionary<string, string[]> { [field] = [message] });

    public static WriteResult Invalid(IReadOnlyDictionary<string, string[]> errors) =>
        new(WriteStatus.Invalid, Error: string.Join(" ", errors.Values.SelectMany(v => v)), Errors: errors);

    public static WriteResult Forbidden(string message) => new(WriteStatus.Forbidden, Error: message);

    public static WriteResult Conflict(string message) => new(WriteStatus.Conflict, Error: message);
}

/// <summary>
/// The shared writer for accounts, categories and transactions. Online saves and device sync pushes follow
/// the same rules (D15, D17): accounts are loaded from the company only, <see cref="PostingRules"/> decides which
/// fit, <see cref="EntryRules"/> who may write, every write gets a server version and transactions are audited.
/// <c>expectedVersion</c> is the server version a change was based on; null (online saves) means last writer wins.
/// Online deletes return 404 for a missing or already deleted row. A versioned delete sent again by a device
/// acknowledges the earlier delete without writing another version or audit record.
/// </summary>
internal sealed partial class BooksWriter(PostgresDbContext db, TimeProvider clock, Guid companyId, CompanyMember member)
{
    // Every entry point runs its reads, validation and audit under the same lock as its version claim.
    // In a sync batch this transaction covers exactly one item.
    private async Task<WriteResult> WriteAsync(Func<Task<WriteResult>> prepare)
    {
        try
        {
            return await db.WriteWithVersionAsync(companyId, member.UserId, clock.GetUtcNow().UtcDateTime,
                prepare, static result => result.ChangedRows);
        }
        catch (DbUpdateException ex) when (IsRecordIdConflict(ex))
        {
            // Two different companies have separate locks, but client-generated ids must be unique across both.
            db.ChangeTracker.Clear();
            return WriteResult.Conflict("That id is already in use.");
        }
    }

    internal static bool IsRecordIdConflict(DbUpdateException ex) => ex.InnerException is PostgresException
    {
        SqlState: PostgresErrorCodes.UniqueViolation,
        ConstraintName: "PK_Accounts" or "PK_PartyCategories" or "PK_Transactions" or "PK_Attachments" or "PK_Companies"
            or "PK_Invoices" or "PK_Products",
    };

    private async Task<(string Zone, DateOnly Today)> TodayAsync()
    {
        var zone = await db.Companies.Where(c => c.Id == companyId).Select(c => c.TimeZoneId).SingleAsync();
        return (zone, CompanyClock.Today(zone, clock));
    }
}
