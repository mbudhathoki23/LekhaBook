using System.Text.Json;
using System.Text.Json.Serialization;

namespace RudhraLekha.Contracts;

/// <summary>Wire names are also persisted in the device outbox. Keep them stable across releases.</summary>
public static class SyncEntityType
{
    // Pulled rows use Account for all three account kinds, and Transaction for adjustments.
    public const string Account = "Account";
    public const string Party = "Party";
    public const string MoneyAccount = "MoneyAccount";
    public const string Category = "Category";
    public const string PartyCategory = "PartyCategory";
    public const string Transaction = "Transaction";
    public const string Adjustment = "Adjustment";
    public const string Attachment = "Attachment";
    public const string Invoice = "Invoice";
    public const string Product = "Product";

    /// <summary>Identify the actual row when matching queue entries, downloaded records and push replies.</summary>
    public static string RowType(string entityType) => entityType switch
    {
        Party or MoneyAccount or Category => Account,
        Adjustment => Transaction,
        _ => entityType,
    };
}

public static class SyncOperation
{
    public const string Create = "Create";
    public const string Update = "Update";
    public const string Delete = "Delete";
    public const string Void = "Void";
}

public static class SyncProtocol
{
    public const int MaxPushItems = 200;
    public const int DefaultPullSize = 500;

    /// <summary>
    /// Which rows a client can read, sent with every pull. 1 (or none) is the first release; 2 adds sales and purchase
    /// documents, products and VAT (D56); 3 adds the stock details of a product (D70). The server refuses to send rows a
    /// client can't read, or would read only in part.
    /// </summary>
    public const int Schema = 3;

    /// <summary>Options for queued changes and device reads. Existing server pull payloads keep their original casing.</summary>
    public static JsonSerializerOptions CreateJsonOptions() => new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
}

/// <summary>
/// One queued change. The entity and operation select the JSON payload. Creates include the device-generated
/// id, and subsequent edits carry the version they were based on. A retry keeps the same idempotency key.
/// </summary>
public sealed record PushItem(
    string EntityType,
    string Operation,
    string Payload,
    string IdempotencyKey,
    long BaseVersion = 0);

public sealed record SyncUpdatePayload(Guid Id, UpdateTransactionRequest Entry);

public sealed record SyncVoidPayload(Guid Id);

public sealed record SyncPartyUpdatePayload(Guid Id, SavePartyRequest Party);

public sealed record SyncMoneyAccountUpdatePayload(Guid Id, SaveMoneyAccountRequest Account);

public sealed record SyncDeletePayload(Guid Id);

public sealed record SyncAdjustmentPayload(Guid AccountId, AdjustBalanceRequest Adjustment);

/// <summary>Result of processing one push item.</summary>
public sealed record PushItemResult(
    string IdempotencyKey,
    bool Ok,
    string? Error,
    string? FinalVoucherNo,
    long? Version);

/// <summary>Request to push a batch of outbox items.</summary>
public sealed record PushRequest(IReadOnlyList<PushItem> Items);

/// <summary>Response from a push batch.</summary>
public sealed record PushResponse(IReadOnlyList<PushItemResult> Results);

/// <summary>One row returned by pull (includes soft-deleted rows).</summary>
public sealed record PulledRow(
    string EntityType,
    Guid Id,
    long Version,
    DateTime UpdatedAtUtc,
    Guid? UpdatedBy,
    string? UpdatedOnDevice,
    bool IsDeleted,
    string Payload);

/// <summary>
/// Rows changed since the given version, oldest first. <paramref name="LatestVersion"/> is the cursor to ask from
/// next: the last row's version when the page is full, otherwise the company's latest version.
/// </summary>
public sealed record PullResponse(
    long LatestVersion,
    IReadOnlyList<PulledRow> Rows);
