using RudhraLekha.Domain;
using RudhraLekha.UI.Services;
using MudBlazor;

namespace RudhraLekha.UI.Pages.Reports;

/// <summary>One report screen: where it is, what it is called and who may open it.</summary>
/// <param name="Key">Resource keys are <c>Reports.{Key}</c> and <c>Reports.{Key}.Help</c>.</param>
/// <param name="Permission">The <c>reports.*</c> grant (AGENT_PLAN § 4.2).</param>
/// <param name="Needs">The data rights the report reads; any one of them is enough.</param>
/// <param name="NeedsAll">Every one of <paramref name="Needs"/> is needed, because a part would give a wrong total.</param>
public sealed record ReportLink(string Group, string Key, string Href, string Icon, string Permission, IReadOnlyList<string> Needs, bool NeedsAll = false)
{
    public bool IsAllowed(ISessionService session) =>
        session.Can(Permission) && (Needs.Count == 0 || (NeedsAll ? Needs.All(session.Can) : Needs.Any(session.Can)));
}

/// <summary>The v1 report list (docs/discovery/05-reports.md).</summary>
public static class ReportCatalog
{
    private static readonly string[] Parties = [Domain.Permission.CustomersView, Domain.Permission.SuppliersView];

    private static readonly string[] Accounts = [Domain.Permission.AccountsView];

    private static readonly string[] IncomeExpense = [Domain.Permission.IncomeExpenseView];

    public static readonly ReportLink DayBook =
        new("Transactions", "DayBook", "reports/day-book", Icons.Material.Filled.Today, Domain.Permission.ReportsTransactions, []);

    public static readonly ReportLink AllEntries =
        new("Transactions", "AllEntries", "reports/all-entries", Icons.Material.Filled.ListAlt, Domain.Permission.ReportsTransactions, []);

    public static readonly ReportLink PartyStatement =
        new("Parties", "PartyStatement", "reports/party-statement", Icons.Material.Filled.Person, Domain.Permission.ReportsParty, Parties);

    public static readonly ReportLink AllParties =
        new("Parties", "AllParties", "reports/all-parties", Icons.Material.Filled.People, Domain.Permission.ReportsParty, Parties);

    public static readonly ReportLink IncomeExpenseSummary =
        new("IncomeExpense", "IncomeExpense", "reports/income-expense", Icons.Material.Filled.PieChart, Domain.Permission.ReportsIncomeExpense, IncomeExpense);

    public static readonly ReportLink CashStatement =
        new("Business", "Cash", "reports/cash", Icons.Material.Filled.Payments, Domain.Permission.ReportsBusinessStatus, Accounts);

    public static readonly ReportLink BankStatement =
        new("Business", "Bank", "reports/bank", Icons.Material.Filled.AccountBalance, Domain.Permission.ReportsBusinessStatus, Accounts);

    public static readonly ReportLink SalesRegister =
        new("Documents", "SalesRegister", "reports/sales-register", Icons.Material.Filled.PointOfSale, Domain.Permission.ReportsTransactions, [Domain.Permission.SalesView]);

    public static readonly ReportLink PurchaseRegister =
        new("Documents", "PurchaseRegister", "reports/purchase-register", Icons.Material.Filled.ShoppingCart, Domain.Permission.ReportsTransactions, [Domain.Permission.PurchasesView]);

    public static readonly ReportLink Vat =
        new("Documents", "Vat", "reports/vat", Icons.Material.Filled.Percent, Domain.Permission.ReportsTransactions,
            [Domain.Permission.SalesView, Domain.Permission.PurchasesView], NeedsAll: true);

    // The server asks for the same rights (StockRules). Part of the documents would give a wrong balance.
    private static ReportLink Stock(string key, string href, string icon) =>
        new("Stock", key, href, icon, Domain.Permission.ReportsTransactions, StockRules.ReportPermissions, NeedsAll: true);

    public static readonly ReportLink StockSummary = Stock("StockSummary", "reports/stock-summary", Icons.Material.Filled.Inventory2);

    public static readonly ReportLink StockLedger = Stock("StockLedger", "reports/stock-ledger", Icons.Material.Filled.SwapVert);

    public static readonly ReportLink StockValuation = Stock("StockValuation", "reports/stock-valuation", Icons.Material.Filled.Layers);

    public static readonly IReadOnlyList<ReportLink> All =
        [DayBook, AllEntries, SalesRegister, PurchaseRegister, Vat, StockSummary, StockLedger, StockValuation, PartyStatement, AllParties, IncomeExpenseSummary, CashStatement, BankStatement];
}
