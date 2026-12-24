using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>A restore is a new copy. A migration and its retries must retain the device's identifiers.</summary>
public enum SnapshotPurpose
{
    Restore,
    FirstUpload,
    RetryUpload,
}

/// <summary>Validate a complete set of books before either provider starts writing records.</summary>
public static partial class OfflineSnapshot
{
    public static (CompanyBooks? Books, Dictionary<string, string[]> Errors) Read(
        MigrateOfflineCompanyRequest source, SnapshotPurpose purpose, Guid userId, DateTime nowUtc)
    {
        var restore = purpose == SnapshotPurpose.Restore;
        if (source.PartyCategories is null || source.Accounts is null || source.Transactions is null)
        {
            return Invalid("company", "The snapshot must include party categories, accounts and transactions.");
        }

        if (!restore && (source.PartyCategories.Count > 500 || source.Accounts.Count > 5000 || source.Transactions.Count > 25000))
        {
            return Invalid("company", "Offline snapshot exceeds migration size limits.");
        }

        if (!restore && source.CompanyId == Guid.Empty)
        {
            return Invalid("companyId", "A company id is required.");
        }

        if (string.IsNullOrWhiteSpace(source.Name) || source.Name.Trim().Length > BookFieldLimits.Name)
        {
            return Invalid("name", $"Required, at most {BookFieldLimits.Name} characters.");
        }

        var calendar = CalendarMode.BS;
        if (!string.IsNullOrWhiteSpace(source.Calendar) && !TryParse(source.Calendar, out calendar))
        {
            return Invalid("calendar", "Calendar must be BS or AD.");
        }

        // Older SQLite books may have longer text. Restore it intact, but report it before a server upload.
        if (!restore)
        {
            var errors = MasterValidation.CompanyContactErrors(source.Phone, source.Address, source.Pan);
            if (source.Currency?.Trim().Length > BookFieldLimits.Currency)
                errors["currency"] = ["Use a three-letter currency code."];
            if (source.TimeZoneId?.Trim().Length > BookFieldLimits.TimeZoneId)
                errors["timeZoneId"] = ["The time zone name is too long."];
            if (errors.Count > 0) return (null, errors);
        }

        var company = new Company
        {
            Id = restore ? Guid.CreateVersion7() : source.CompanyId,
            Name = source.Name.Trim(),
            Phone = source.Phone?.Trim(),
            Address = source.Address?.Trim(),
            Pan = source.Pan?.Trim(),
            Calendar = calendar,
            FiscalYearStartMonth = source.FiscalYearStartMonth is >= 1 and <= 12 ? source.FiscalYearStartMonth : 4,
            Currency = string.IsNullOrWhiteSpace(source.Currency) ? "NPR" : source.Currency.Trim(),
            TimeZoneId = string.IsNullOrWhiteSpace(source.TimeZoneId) ? CompanyClock.DefaultTimeZoneId : source.TimeZoneId.Trim(),
            VatRegistered = source.VatRegistered,
            VatRate = source.VatRate is > 0 and <= 100 ? source.VatRate : 13m,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
        };

        var reader = new Reader(company.Id, userId, nowUtc, restore);
        return reader.ReadRows(source, company, purpose);
    }

    private static (CompanyBooks?, Dictionary<string, string[]>) Invalid(string field, params string[] messages) =>
        (null, new() { [field] = messages });

    private static bool TryParse<T>(string? value, out T parsed) where T : struct, Enum =>
        Enum.TryParse(value, ignoreCase: true, out parsed) && Enum.IsDefined(parsed);

    private sealed partial class Reader(Guid companyId, Guid userId, DateTime now, bool restore)
    {
        // Maps are keyed by the original id even when the value has a new id on restore.
        private readonly Dictionary<Guid, PartyCategory> _categories = [];
        private readonly Dictionary<Guid, Account> _accounts = [];

        public (CompanyBooks?, Dictionary<string, string[]>) ReadRows(
            MigrateOfflineCompanyRequest source, Company company, SnapshotPurpose purpose)
        {
            foreach (var category in source.PartyCategories)
            {
                if (category is null || category.Id == Guid.Empty || _categories.ContainsKey(category.Id)
                    || string.IsNullOrWhiteSpace(category.Name)
                    || (!restore && category.Name.Trim().Length > BookFieldLimits.PartyCategoryName))
                {
                    return Invalid("partyCategories", "Invalid party category in offline snapshot.");
                }

                _categories.Add(category.Id, Stamp(new PartyCategory { Name = category.Name.Trim() }, category.Id, category.IsDeleted));
            }

            foreach (var account in source.Accounts)
            {
                if (AddAccount(account) is { } error) return Invalid("accounts", error);
            }

            if (AddDocuments(source, company) is { } documentError) return Invalid("invoices", documentError);

            var transactions = new List<Transaction>(source.Transactions.Count);
            var seen = new HashSet<Guid>();
            foreach (var entry in source.Transactions)
            {
                if (entry is null || entry.Id == Guid.Empty || !seen.Add(entry.Id))
                {
                    return Invalid("transactions", "Duplicate or missing transaction id.");
                }

                if (AddTransaction(entry, transactions) is { } errors) return Invalid("transactions", [.. errors]);
            }

            if (CheckPostings(transactions) is { } postingError) return Invalid("invoices", postingError);

            var accounts = _accounts.Values.ToList();
            if (purpose == SnapshotPurpose.FirstUpload)
            {
                // Defaults have fresh ids. Generating them again on retry would duplicate every seeded account.
                if (accounts.Count == 0)
                {
                    accounts.AddRange(CompanySeeder.DefaultAccounts(companyId, now, userId));
                }
                else if (!accounts.Any(a => a.Type == AccountType.System && !a.IsDeleted))
                {
                    accounts.Add(CompanySeeder.AdjustmentAccount(companyId, now, userId));
                }
            }

            return (new CompanyBooks(company, [.. _categories.Values], accounts, transactions, [.. _products.Values], [.. _invoices.Values]), []);
        }

        private string? AddAccount(MigrateAccountDto? item)
        {
            if (item is null || item.Id == Guid.Empty || _accounts.ContainsKey(item.Id) || string.IsNullOrWhiteSpace(item.Name)
                || item.Name.Trim().Length > BookFieldLimits.Name)
            {
                return "Invalid account in offline snapshot.";
            }

            if (!TryParse<AccountType>(item.Type, out var type)) return $"Unknown account type '{item.Type}'.";
            if (!TryParse<BalanceSide>(item.OpeningSide, out var side)) return $"Account '{item.Name}' has an invalid opening side.";
            var partyType = type == AccountType.Party ? MasterValidation.ParsePartyType(item.PartyType) : null;
            if (type == AccountType.Party && partyType is null) return $"Party '{item.Name}' needs a valid PartyType.";
            if (item.OpeningBalance != 0 && !PostingRules.IsValidAmount(item.OpeningBalance))
            {
                return $"Account '{item.Name}' has an invalid opening balance.";
            }

            BookRole? role = null;
            if (item.Role is not null)
            {
                if (!TryParse<BookRole>(item.Role, out var parsed) || InvoiceRules.TypeOf(parsed) != type) return $"Account '{item.Name}' has an invalid role.";
                role = parsed;
            }

            PartyCategory? category = null;
            if (item.PartyCategoryId is { } id && !_categories.TryGetValue(id, out category))
            {
                return $"Account '{item.Name}' uses a party category missing from this company.";
            }

            if (!restore && (item.Phone?.Trim().Length > BookFieldLimits.Phone || item.Email?.Trim().Length > BookFieldLimits.Email
                || item.Address?.Trim().Length > BookFieldLimits.Address || item.Pan?.Trim().Length > BookFieldLimits.Pan
                || item.AccountHolderName?.Trim().Length > BookFieldLimits.Name || item.AccountNumber?.Trim().Length > BookFieldLimits.AccountNumber))
            {
                return $"Account '{item.Name}' has a contact or bank field that is too long.";
            }

            var account = new Account
            {
                Name = item.Name.Trim(),
                Type = type,
                Role = role,
                IsSystem = item.IsSystem,
                IsActive = item.IsActive,
                OpeningBalance = item.OpeningBalance,
                OpeningSide = side,
                OpeningAsOf = item.OpeningAsOf,
                PartyType = partyType,
                Phone = item.Phone?.Trim(),
                Email = item.Email?.Trim(),
                Address = item.Address?.Trim(),
                Pan = item.Pan?.Trim(),
                PartyCategoryId = category?.Id,
                AccountHolderName = item.AccountHolderName?.Trim(),
                AccountNumber = item.AccountNumber?.Trim(),
            };
            _accounts.Add(item.Id, Stamp(account, item.Id, item.IsDeleted));
            return null;
        }

        private IReadOnlyList<string>? AddTransaction(MigrateTransactionDto item, List<Transaction> transactions)
        {
            if (!TryParse<TransactionType>(item.Type, out var type)) return [$"Unknown transaction type '{item.Type}'."];
            if (!TryParse<TransactionStatus>(item.Status, out var status)) return [$"Unknown transaction status '{item.Status}'."];
            if (!_accounts.TryGetValue(item.FromAccountId, out var from) || !_accounts.TryGetValue(item.ToAccountId, out var to))
            {
                return ["A transaction references an account not included in this company."];
            }

            if (!restore && (item.VoucherNo?.Trim().Length > BookFieldLimits.VoucherNo
                || item.Remarks?.Trim().Length > BookFieldLimits.Remarks || item.ChequeNo?.Trim().Length > BookFieldLimits.ChequeNo))
            {
                return ["A transaction has a voucher number, remarks or cheque number that is too long."];
            }

            var entry = Stamp(new Transaction
            {
                Type = type,
                VoucherNo = string.IsNullOrWhiteSpace(item.VoucherNo) ? item.Id.ToString() : item.VoucherNo.Trim(),
                IsManualNo = item.IsManualNo,
                IsProvisionalNo = item.IsProvisionalNo,
                Date = item.Date,
                Amount = item.Amount,
                FromAccountId = from.Id,
                ToAccountId = to.Id,
                Remarks = item.Remarks?.Trim(),
                ChequeNo = item.ChequeNo?.Trim(),
                ChequeDate = item.ChequeDate,
                Status = status,
            }, item.Id, item.IsDeleted);
            if (item.InvoiceId is { } invoiceId && LinkToInvoice(entry, item.Id, invoiceId) is { } broken) return [broken];
            var errors = PostingRules.Validate(entry, from, to);
            if (errors.Count > 0) return errors;
            transactions.Add(entry);
            return null;
        }

        private T Stamp<T>(T row, Guid originalId, bool deleted) where T : SyncEntity
        {
            if (!restore) row.Id = originalId;
            row.CompanyId = companyId;
            row.IsDeleted = deleted;
            row.CreatedBy = row.UpdatedBy = userId;
            row.CreatedAtUtc = row.UpdatedAtUtc = now;
            return row;
        }
    }
}
