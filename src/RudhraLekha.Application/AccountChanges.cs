using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>Apply the editable fields of validated forms. The caller owns identity, permissions and sync metadata.</summary>
public static class AccountChanges
{
    public static void ApplyParty(Account party, SavePartyRequest request, PartyType type, DateOnly asOf)
    {
        party.Name = request.Name.Trim();
        party.PartyType = type;
        party.Phone = MasterValidation.Clean(request.Phone);
        party.Email = MasterValidation.Clean(request.Email);
        party.Address = MasterValidation.Clean(request.Address);
        party.Pan = MasterValidation.Clean(request.Pan);
        party.PartyCategoryId = request.CategoryId;
        party.OpeningBalance = request.OpeningBalance;
        party.OpeningSide = MasterValidation.ParseOpeningSide(request.OpeningSide)!.Value;
        party.OpeningAsOf = asOf;
    }

    public static bool CanChangeType(Account account, AccountType type) =>
        type == account.Type || (!account.IsSystem && MasterValidation.AddableMoneyTypes.Contains(type));

    public static void ApplyMoneyAccount(Account account, SaveMoneyAccountRequest request, AccountType type, DateOnly asOf)
    {
        var bankDetails = type is AccountType.Bank or AccountType.Wallet;
        account.Name = request.Name.Trim();
        account.Type = type;
        account.AccountHolderName = bankDetails ? MasterValidation.Clean(request.AccountHolderName) : null;
        account.AccountNumber = bankDetails ? MasterValidation.Clean(request.AccountNumber) : null;
        // The form sends one signed balance. A negative opening means overdrawn.
        account.OpeningBalance = Math.Abs(request.OpeningBalance);
        account.OpeningSide = request.OpeningBalance < 0 ? BalanceSide.Credit : BalanceSide.Debit;
        account.OpeningAsOf = asOf;
    }
}
