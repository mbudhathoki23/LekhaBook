using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>The company and the linked records that must be saved together on creation, migration or restore.</summary>
public sealed record CompanyBooks(
    Company Company,
    IReadOnlyList<PartyCategory> Categories,
    IReadOnlyList<Account> Accounts,
    IReadOnlyList<Transaction> Transactions,
    IReadOnlyList<Product> Products,
    IReadOnlyList<Invoice> Invoices)
{
    public static CompanyBooks Create(Company company, Guid userId) =>
        new(company, [], CompanySeeder.DefaultAccounts(company.Id, company.CreatedAtUtc, userId), [], [], []);
}
