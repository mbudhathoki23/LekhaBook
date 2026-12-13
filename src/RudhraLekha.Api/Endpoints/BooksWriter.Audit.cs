using System.Text.Json;
using RudhraLekha.Domain;

namespace RudhraLekha.Api.Endpoints;

internal sealed partial class BooksWriter
{
    private static string Snapshot(Transaction t) => JsonSerializer.Serialize(new
    {
        Type = t.Type.ToString(),
        t.VoucherNo,
        t.Date,
        t.Amount,
        t.FromAccountId,
        t.ToAccountId,
        t.Remarks,
        t.ChequeNo,
        t.ChequeDate,
        Status = t.Status.ToString(),
    });

    private void Audit(Transaction transaction, string action, string? before) =>
        db.AuditLogs.Add(new AuditLog
        {
            CompanyId = companyId,
            EntityType = nameof(Transaction),
            EntityId = transaction.Id,
            Action = action,
            BeforeJson = before,
            AfterJson = Snapshot(transaction),
            UserId = member.UserId,
            AtUtc = clock.GetUtcNow().UtcDateTime,
        });

    private static string SnapshotAccount(Account a) => JsonSerializer.Serialize(new
    {
        a.Name,
        Type = a.Type.ToString(),
        PartyType = a.PartyType?.ToString(),
        a.Phone,
        a.Email,
        a.Address,
        a.Pan,
        a.PartyCategoryId,
        a.OpeningBalance,
        OpeningSide = a.OpeningSide.ToString(),
        a.OpeningAsOf,
        a.AccountHolderName,
        a.AccountNumber,
        a.IsDeleted,
    });

    private void AuditAccount(Account account, string action, string? before, CategoryAudit audit = CategoryAudit.FullAccount) =>
        db.AuditLogs.Add(new AuditLog
        {
            CompanyId = companyId,
            EntityType = nameof(Account),
            EntityId = account.Id,
            Action = action,
            BeforeJson = before,
            AfterJson = action switch
            {
                "Delete" => null,
                _ when audit == CategoryAudit.Summary => JsonSerializer.Serialize(new { account.Name, Type = account.Type.ToString() }),
                _ => SnapshotAccount(account),
            },
            UserId = member.UserId,
            AtUtc = clock.GetUtcNow().UtcDateTime,
        });
}
