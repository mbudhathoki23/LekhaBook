# Agent prompt: product stock and FIFO stock reports

Paste everything below the line into a new agent session opened at the repository root.

---

## Goal

Add stock to Rudhra Lekha, on the web (online) and in the MAUI app (offline, then synced):

- each product can have an **opening stock** (quantity and rate)
- **purchase bills add** stock and **sales invoices subtract** it
- **stock reports** show opening + purchases − sales = balance, in quantity and in value, with the value worked out by **FIFO** (first in, first out)

The owner has approved this work. It moves stock out of the "Out of scope for v1" list in `docs/AGENT_PLAN.md` § 2 and changes D50, which says that no stock is kept.

**Not part of this work:** stock adjustments, sales and purchase returns, warehouses, batches and expiry, unit conversion, low-stock alerts, stock warnings on the sales form, and posting stock or cost of goods sold to the ledger. Do not build them. Do not change the Income & Expense report.

## Read first

1. `CLAUDE.md`, `docs/AGENT_PLAN.md` §§ 4.2, 5, 6, 7 and 8, and `docs/DECISIONS.md`. D41, D44, D48 and D50–D66 constrain this work directly.
2. The code you will extend:
   - `Invoices.cs`, `InvoiceMath.cs` and `InvoiceRules.cs` in `RudhraLekha.Domain`
   - `InvoiceChanges.cs` (it also holds `ProductChanges`), `InvoiceReports.cs` and `OfflineSnapshot.Invoices.cs` in `RudhraLekha.Application`
   - `InvoiceQueries.cs` in `RudhraLekha.Data`
   - `SyncEndpoints.cs`, `InvoiceEndpoints.cs` and `BooksWriter.Invoices.cs` in `RudhraLekha.Api`
   - `ReportCatalog.cs`, `VatReport.razor` and `ProductForm.razor` in `RudhraLekha.UI`

Work on the current branch (`main`) in this checkout. Do not create a branch or worktree. Stage only files you changed for this task. Never put real business data in tests or screenshots.

## Settled design

Build this. If the code proves a point unworkable, stop and explain before choosing something else.

### Stock is calculated, never stored

`Product` and `Invoice` rows are the only source. Do not add a stock balance, a cost layer or a movement table. This follows the rule for account balances, and it means that editing, voiding or backdating a document corrects the stock by itself.

### Product fields

Add to `Product`:

| Field | Type | Meaning |
|---|---|---|
| `TrackStock` | bool, database default false | Services and existing products stay untracked until the user turns it on. The form for a new product starts with it on. |
| `OpeningQuantity` | decimal (18,3), default 0 | Zero or more |
| `OpeningRate` | decimal (18,2), default 0 | Cost per unit, zero or more |
| `OpeningAsOf` | date, nullable | The opening is the stock at the start of this day, and documents dated earlier are ignored for this product. Empty means before the first document. |

Opening value = quantity × rate, rounded to 2 places. `OpeningAsOf` lets a business that already has months of documents count its stock today and start from there.

### What moves stock

| Source | Quantity | Value |
|---|---|---|
| Opening stock | in | opening value |
| Line of a live `PurchaseBill` | in | the line's cost |
| Line of a live `SalesInvoice` | out | FIFO cost, never the selling price |
| Proforma, void or deleted document | nothing | nothing |
| Line with no `ProductId`, or whose product is not tracked | nothing | nothing |

**Cost of a purchase line** = `Net − BillDiscount`, so both discounts reduce it. When `TaxClaimable` is false, VAT is part of the cost (D52): for each tax rate, share that rate's VAT over its lines in proportion to `Net − BillDiscount`, with the rounding remainder on the last line that has an amount. `InvoiceMath.Share` already does this kind of split; reuse it. The line costs of a bill must add up exactly to its `Purchase` ledger entry.

### FIFO calculation

Write one pure calculator in `RudhraLekha.Domain`, used by both the device and the server. Use `decimal` and round money to 2 places with `MidpointRounding.AwayFromZero`.

1. **Order:** opening first, then by date. On the same date, purchases come before sales. Then `CreatedAtUtc`, document id and line number.
2. Each inward movement creates a layer with a quantity and a **total value**. Never store or reuse a rounded unit cost.
3. A sale takes from the oldest layer first. Cost taken from a layer = round(remaining value × quantity taken ÷ remaining quantity). Taking the whole remaining quantity takes the whole remaining value, so no paisa is lost.
4. **Selling more than is in stock is allowed**, because two offline phones cannot check each other. The balance becomes negative, its value is 0, and the report marks it "cost not known". The next purchase fills the shortage first, and that cost counts on the date of the purchase.
5. Movements after the report's end date are not read, so a report "as of" a date is not affected by later purchases.

For every product and every period: opening value + purchase value − cost of sales = closing value, the same holds for quantities, and each period's closing equals the next period's opening.

When the opening stock's date falls inside the report period, show it in the Opening column, not as a purchase.

These worked examples must be tests:

| Case | Movements | Expected |
|---|---|---|
| Basic | Opening 10 @ 100; buy 20 @ 110; sell 15 | Opening 10 / 1,000.00; purchases 20 / 2,200.00; sales 15 / cost 1,550.00; balance 15 / 1,650.00 |
| Rounding | Buy 3 for 100.00 in total; sell 1, three times | Costs 33.33, 33.34, 33.33; balance 0 / 0.00 |
| Oversold | Day 1 sell 5; day 2 buy 8 @ 50 | As of day 1: −5 / 0.00, 5 without a cost. Day 2 alone: opening −5 / 0.00, purchases 8 / 400.00, sales 0 / cost 250.00, balance 3 / 150.00 |
| Discounts, claimable VAT | Buy 10 × 100 less 10%, bill discount 5%, VAT 13%; sell 4 | Layer 855.00; cost 342.00; balance 6 / 513.00 |
| Discounts, VAT not claimable | Same bill, `TaxClaimable` false | Layer 966.15; cost 386.46; balance 6 / 579.69 |

### Units

There is no unit conversion. On the document form, a line linked to a tracked product uses the product's unit, and the unit box is read-only. Saved lines may have another unit: count their quantity as entered, and show a warning in the reports that names the product.

### Deleting a product

Refuse to delete a product that has opening stock or a line on a live purchase bill or sales invoice, and suggest making it inactive instead. A deletion can still arrive from another device at the same time as a sale, so the reports must include a deleted product that has movements.

### Reports

Add a "Stock" group to `ReportCatalog` with three reports. Each follows the existing report pages (`ReportPage`, `ReportHeader`), and has print and CSV.

1. **Stock summary** (period). One row per tracked product: opening quantity and value, purchase quantity and value, sales quantity and cost, balance quantity and value. Total the value columns only, because quantities have different units. Include name search and a switch that hides products with no stock and no movement. A row opens the stock ledger.
2. **Stock ledger** (one product, period). Opening line, then every movement: date, document number (opens the document), party, in, out, value, running quantity and running value. Closing line. The cost that a purchase gives to an earlier shortage is its own line.
3. **FIFO valuation** (as of a date). For each product, the remaining layers: date, source document or "Opening stock", quantity left, unit cost (for display) and value; then a product total and a grand total. The grand total equals the stock summary's closing value on the same date.

When documents are ignored because they are dated before `OpeningAsOf`, say so on the stock ledger. When no product is tracked, explain how to turn tracking on and link to Products.

### Permissions

Add no new permissions. A stock report needs `reports.transactions` and **all** of `products.view`, `sales.view` and `purchases.view`, since a part of the data would give a wrong balance (`NeedsAll`, as on the VAT report). The server checks this on the stock endpoints, and the device checks it in its own service. Opening stock is edited with the existing `products.*` grants.

### Where it runs

Document summaries carry no lines, so do not load every document into the UI. Add an `IStockService` interface in `RudhraLekha.UI` with an API implementation and a SQLite one, registered where `IInvoiceService` is. Both read movements through one shared query in `RudhraLekha.Data` that selects only the columns it needs, and pass them to the calculator. Every query is filtered by `CompanyId`.

## Traps in the existing code

Each of these gives wrong stock without a compile error. Handle each one and cover it with a test.

1. **A changed product link is ignored as "no change".** `InvoiceChanges.SameContent` and `Holds` leave out `ProductId` on purpose, because it was only a reference. A device edit that changes only the link would be answered as a replay and lost. Include the link in both. `StageInvoiceAsync` clears links to unknown products, so apply the same clearing to the incoming document before comparing, or a genuine retry becomes a false conflict. Check all three callers of `SameContent`, including the company migration endpoint.
2. **An older app would erase the opening stock.** `ProductChanges.Apply` overwrites every field. An older app, or a change queued before the app was updated, sends no stock fields. Make the new fields on `SaveProductRequest` able to say "not sent", and keep the saved values in that case. Clearing `OpeningAsOf` on purpose must still work.
3. **An older app would drop the new fields on download, then never fetch them again** after it is updated, because its cursor has moved on. Raise `SyncProtocol.Schema` to 3, and answer 426 to a client below 3 when a product with stock data changed after its cursor. Never use 403, which makes devices delete the company's books (D56).
4. **Backups and upgrades list product fields by hand:** `MigrateProductDto`, `LocalBooksStore.Backup.cs`, `OfflineSnapshot.Invoices.cs` and `CompanyEndpoints.Migration.cs`. Older backup files must still restore, with tracking off.
5. **Money precision is `(18,2)` everywhere** unless it is set. `OpeningQuantity` needs `(18,3)`.
6. **Production migrates itself, and a rollback keeps the new schema** (D41). New columns must be nullable or have database defaults. Add migrations to both PostgreSQL and SQLite.
7. **Products are last writer wins** because a product "holds no money" (`UpdateProductAsync`). An opening stock now affects value. Keep last writer wins, make sure the audit log records the replaced opening values, and update that comment and the "no stock is kept" comment on `Product`.
8. **Typing over the item name clears the product link** (`InvoiceLineEditor.DescribeAsync`), so that line stops moving stock. Keep that behaviour, and show on the line whether it is linked to a tracked product, so the user can see it.

## Screens

- **Product form:** a "Track stock" switch, with opening quantity, opening rate, "Opening as of" date and the calculated opening value shown under it when it is on. When the product is already on documents and tracking is being turned on, fill in the company's today as the date.
- **Reports:** tables on a desktop, cards or a compact layout on a phone at 360 px, with no sideways page scrolling. Negative balances are marked with text, not colour alone.
- Follow D61 for the look, D20 for dates in the company's calendar, and D64 if one page serves two addresses.
- Add every new string to all six `SharedResource*.resx` files. Update the `product` and reports topics in all six `Help/help.*.json` files (D66). Check right-to-left layout in Arabic.

## Order of work

Write tests first in each phase. Finish a phase only when its check passes, then commit it with a `<type>: <description>` message and no attribution line.

1. **Decisions.** Record the design in `docs/DECISIONS.md` after the last entry, note there what changes in D50, and update the scope and model sections of `docs/AGENT_PLAN.md`. *Done when* every "Settled design" heading is covered.
2. **Domain.** Purchase line cost and the FIFO calculator. *Done when* all worked examples pass, and a test with many random movements confirms the opening + purchases − sales = closing rule, consecutive periods, and that no layer goes below zero.
3. **Server.** Fields, both migrations, product validation, the shared query and the stock endpoints. *Done when* integration tests on real PostgreSQL cover create, edit, void, a backdated purchase, a proforma before and after conversion, permissions, another company's ids, and the read-only plan state (D35).
4. **Device and sync.** *Done when* tests cover traps 1–4, and the same books give identical reports on the device and the server.
5. **Screens and reports.** *Done when* component tests pass, and you have run the full flow in the web app at 360×640 and 1440×900: add a product with opening stock, buy, sell, open the three reports, void the sale, and see the stock return. View the print output of each report, including one that spans pages.
6. **Final checks.** *Done when* a test shows that, with every purchase line linked to a tracked product, the purchase value in the stock summary equals the Purchases ledger for the same period. Also time the stock summary with 5,000 products and 25,000 documents on both databases and report the figures. If it takes more than about 2 seconds, improve the query or add an index; do not store balances.

Run the tests against the throwaway database. A **skipped** database test does not count as passed:

```powershell
./scripts/test-postgres.ps1 start
$env:LEKHABOOK_TEST_PG = 'Host=localhost;Port=5440;Database=postgres;Username=postgres'
dotnet test RudhraLekha.Server.slnf
```

Also build `src/RudhraLekha.App` for `net11.0-android`, which the solution filter leaves out.

After phase 4 and again at the end, get an independent code review covering the FIFO calculation, tenant isolation, permissions and sync, and fix the serious findings.

## Final report

Tell the owner, in plain language: what works, the test results including any skipped tests, which platforms were really tested, the timing figures, and anything left undone. Attach a sample print of each of the three reports. Say clearly that existing products need tracking turned on and an opening stock entered before they appear in the reports.
