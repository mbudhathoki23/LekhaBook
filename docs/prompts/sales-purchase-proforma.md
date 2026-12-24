# Agent prompt: sales, purchases, discounts, VAT and proforma invoices

Paste everything below the line into a new agent session opened at the repository root.

---

## Goal

Add sales invoices and purchase bills to Rudhra Lekha, on the web (online) and in the MAUI app (offline, then synced). Each document has:

- line items with a **product-wise discount** and a **bill-wise discount**, each entered as a percentage or an amount
- **government tax** (Nepal VAT)
- **attachments**: photos, scans or PDFs of the bill
- **print** for the sales invoice and the purchase bill
- a **proforma invoice** for both sales and purchases, with its own print, which can be converted into the real document

The owner has approved this work. It moves sales invoices, purchase invoices and VAT out of the "Out of scope for v1" list in `docs/AGENT_PLAN.md` § 2. Stock and inventory stay out of scope.

## Read first

1. `CLAUDE.md`, `docs/AGENT_PLAN.md` §§ 4.2, 5, 6, 7 and 8, and all of `docs/DECISIONS.md`. D7, D8, D14–D20, D29–D31, D35, D41–D45 and D48 constrain this work directly.
2. One existing feature from end to end, as the pattern to copy: how a transaction goes from `TransactionForm.razor` through `IDataService` to `ApiDataService` and `BooksWriter.Transactions.cs` (online), and to `LocalBooksStore.Transactions.cs`, `OutboxWriter` and `SyncEndpoints` (offline).

Work on the current default branch in this checkout. Stage only files you changed for this task; `.claude/launch.json` may hold someone else's edit. Never put real business data in tests or screenshots.

## Settled design

Build this. If the code proves a point unworkable, stop and explain before choosing something else.

### Documents

One aggregate, `Invoice : SyncEntity`, with a `Kind`: `SalesInvoice`, `PurchaseBill`, `SalesProforma`, `PurchaseProforma`.

- **Header:** party, date, due date (optional), document number, supplier's bill number (purchases), remarks, bill discount (type and value), stored totals, status (`Posted`, `Void`), and `ConvertedToInvoiceId` on a proforma.
- **Line:** optional product id, description, quantity (3 decimals), unit, rate, line discount (type and value), taxable flag, tax rate, and calculated amounts. A line is a **snapshot**: later changes to the product, the company tax rate or the party never alter a saved document. Snapshot the party name, address and PAN on the header for the same reason.
- **Product:** a small catalogue (name, unit, sale rate, purchase rate, taxable, active). A line may also be free text. No stock quantities.

Header totals are stored because they are part of the issued document. Account and party balances are still computed only from `Transaction` rows.

### Calculation

Write one pure calculator in `RudhraLekha.Domain`, used by the form preview, the device and the server. The server recalculates every document and rejects a request whose totals differ. Use `decimal` and round each step to 2 places with `MidpointRounding.AwayFromZero`:

1. Line gross = quantity × rate.
2. Line net = line gross − line discount.
3. Bill discount applies to the sum of line nets. Allocate it to lines in proportion to line net; the last line with a non-zero net takes the rounding remainder.
4. Taxable amount = allocated nets of taxable lines. Exempt amount = the rest.
5. VAT is calculated once per tax rate on that rate's taxable total, after both discounts.
6. Grand total = taxable + exempt + VAT.

Reject negative values, a percentage over 100, a discount larger than its base, a document with no lines, and a grand total that is not above zero.

These worked examples must be tests:

| Lines | Bill discount | Taxable | Exempt | VAT 13% | Total |
|---|---|---|---|---|---|
| 10 × 100 less 10%, taxable; 2 × 250 less Rs 50, exempt | 5% (67.50) | 855.00 | 427.50 | 111.15 | 1,393.65 |
| 3 lines of 1 × 33.33, all taxable | Rs 10 (3.33, 3.33, 3.34) | 89.99 | 0.00 | 11.70 | 101.69 |

### Tax setting

Add `VatRegistered` (default off) and `VatRate` (default 13) to the company, editable with `settings.business`, and carried to devices the way `Calendar` is. A company that is not VAT registered cannot charge VAT on a sale. A purchase may still carry VAT from the supplier; when the buyer is not registered, that VAT is part of the purchase cost, so post it to the expense account.

Before building the tax invoice print, check the current VAT rate and the required contents of a tax invoice against Nepal's Inland Revenue Department (ird.gov.np), and record the source and date in `docs/DECISIONS.md`. Do not state in the app or docs that it is IRD approved or certified. If the rules require approval for computer-generated invoices, report that to the owner.

### Posting

A `Transaction` moves one amount From (credited) one account To (debited) another, so a posted document creates one or two rows, each with a nullable `InvoiceId`:

| New `TransactionType` | From | To | Amount |
|---|---|---|---|
| `Sale` | Sales (Income) | Party | taxable + exempt |
| `SaleTax` | VAT | Party | VAT |
| `Purchase` | Party | Purchases (Expense) | taxable + exempt |
| `PurchaseTax` | Party | VAT | VAT |

- Skip the tax row when VAT is zero.
- Discounts are netted, not posted to separate accounts.
- Proformas post nothing and never change a balance.
- Payments stay separate: the user records Payment In or Payment Out as today. Paid/unpaid tracking is out of scope.
- Editing a document rewrites its rows in the same commit; voiding it voids them. The ordinary transaction endpoints, sync operations and entry screens must refuse to change a row that has an `InvoiceId`, and point to its document.
- Statements show one line per document (net and VAT combined) that opens the document and includes its attachments. Closing balances must be unchanged by the grouping.

### Numbering

There is no voucher numbering yet (`VoucherNo` holds the entry id), so build it for documents. The server assigns the next number per company, kind and fiscal year under the company version lock. Offline, a document of an online company shows and prints as **Provisional** until push returns the final number. In standalone local mode the device assigns final numbers, and an upgrade to online keeps them and continues the sequence. Void numbers are never reused. Warn, but allow saving, when the same supplier and supplier bill number already exist.

### Converting a proforma

"Convert" opens a new sales invoice or purchase bill filled from the proforma. Saving creates the document and sets `ConvertedToInvoiceId` in one commit. A proforma converts once; if the resulting document is voided, it can be converted again.

### Permissions

Add `sales.*` and `purchases.*` with `create`, `view`, `edit` and `delete`; a proforma uses the permissions of its side. Products use `products.*` in the same form. The Entry Person template lists its grants explicitly, so add create, view, edit and delete for sales and purchases, and view for products. The other templates derive from `AllGrants`; check that each result is sensible. Extend `EntryRules` so own-entries, same-day and lock-date limits apply to documents. The server enforces everything; the UI only hides buttons.

## Traps in the existing code

Each of these breaks something without a compile error. Handle each one and cover it with a test.

1. **Installed apps cannot read new sync types.** `SyncDownloads.ValidateDownload` throws on an unknown `EntityType`, and an unknown `TransactionType` or `AccountType` fails to deserialize, so one new row stops all downloads on an older app. Have new clients send a sync capability number on pull. When a client without it would receive rows it cannot read, answer 426 with a clear "Update the app" message. Never use 403, which makes devices delete the company's books.
2. **The Adjustment account is found by type.** `AdjustmentSystemIdAsync`, `PostingRules.Fits` and the upgrade merge treat any `AccountType.System` account as Adjustment. Give VAT its own `AccountType` and posting role.
3. **Existing companies lack the Sales, Purchases and VAT accounts**, and two offline devices may each create them. Mark them with a stored role on `Account`, look them up by that role, and create missing ones with an id derived from the company id and role, so every device and the server agree. Handle a company that already has a category with the same name. Restore remaps ids (D44), so the lookup must not rely on the derived id.
4. **A write reports one changed row.** `WriteResult.ChangedRow` and `WriteWithVersionAsync` stamp one version. A document changes several rows, and each needs its own version in the same commit. `MergeWithVersionsAsync` shows how to extend the claim.
5. **Sync a document as one aggregate.** Push one item containing the header, lines and the posting row ids chosen by the client. On pull, carry the lines inside the document's payload. `StageAsync` copies scalar values only, so replace the lines explicitly.
6. **Queued edits protect only their own row.** `ApplyDownloadAsync` skips downloaded rows with a queued change. When a document is queued, also skip its posting rows, or a pull overwrites the user's unsent edit.
7. **Final numbers only reach transactions.** `ApplyVersionsAsync` applies `FinalVoucherNo` to `Transaction` only, and the server always returns null today.
8. **Attachments require a transaction.** The upload endpoint, `BooksWriter.Attachments`, the device uploader and the discard code all key on `TransactionId`, but a proforma has none. Add a nullable `InvoiceId` to `Attachment` and require exactly one parent. Keep the D19 limits, D25 capture and D45 retry behaviour, and upload only after the document has synced.
9. **Several places list every table:** `SyncEndpoints.Pull`, `StageRowsAsync`, `RecordPushResultsAsync`, `OutboxDiscard`, `DeleteCompanyCacheAsync`, `AddCompanyBooks`, `OfflineSnapshot`, backup and restore, the company migration endpoint, `IsRecordIdConflict`, and the checks that block deleting an account in use. Older backup files must still restore.
10. **Reports filter by entry type.** Income and Expense counts only `Expense` and `OtherIncome`; add sales and purchases without VAT. The dashboard's money in and out measures cash, so credit sales and purchases stay out of it.
11. **Money precision is set globally** to `(18,2)`. Quantity needs `(18,3)`.
12. **Production migrates itself, and a rollback keeps the new schema** (D41). New columns on existing tables must be nullable or have defaults. Add migrations to both PostgreSQL and SQLite.

## Screens

Put pages in `RudhraLekha.UI`, reusing `EnterNavForm`, `DateField`, `TransactionAttachments`, `BookForm` and the existing list and detail patterns.

- **Sales** and **Purchases** lists, each with Invoices/Bills and Proforma tabs, search, period filter and status. Add them to `NavMenu`; on phones reach them from the dashboard's quick actions, since `BottomNav` is already full.
- **Document form:** party, date, lines, bill discount, VAT, live totals, remarks and attachments. Lines are a grid on desktop and cards on a phone. Enter moves through the line cells and adds a line after the last one.
- **Document detail:** view, edit, void, print, attachments, and Convert on a proforma.
- **Products** list and form, and the VAT settings on the Settings page.

Add every new string to all six `SharedResource*.resx` files. Check right-to-left layout in Arabic.

## Print

Build one print component on its own route, driven by the saved document, used for all four kinds:

- **Heading:** "Tax Invoice" for a VAT sale, "Invoice" for a sale without VAT, "Purchase Bill", or "Proforma Invoice".
- **Contents:** company logo, name, address, phone and PAN; party name, address and PAN; number, date in the company's calendar, due date and supplier bill number; lines with quantity, unit, rate, discount and amount; subtotal, bill discount, taxable amount, exempt amount, VAT with its rate, and grand total; remarks and a signature line.
- **Proforma:** also prints "This is not a tax invoice."
- **Marks:** void and provisional documents are clearly marked on paper.
- **Layout:** A4 portrait, black on white, repeated table header, no row split across pages, totals block kept together.

Web and Windows can use `window.print` as `ReportHeader.razor` does. The MAUI project has no print code, and Android's web view is not expected to support `window.print`. Test it on the emulator; if it does nothing, put printing behind an interface and use each platform's native print service. State plainly which platforms you actually tested.

## Order of work

Write tests first in each phase. Finish a phase only when its check passes, then commit it with a `<type>: <description>` message and no attribution line.

1. **Decisions.** Record the design in `docs/DECISIONS.md` from D50 on, and update the scope, model and permission sections of `docs/AGENT_PLAN.md`. *Done when* every "Settled design" heading has an entry.
2. **Domain.** Calculator, entities, posting rules, permissions. *Done when* both worked examples, every rejection rule and a trial balance that sums to zero are tested.
3. **Server.** Schema, migrations, numbering, endpoints, attachments. *Done when* integration tests on real PostgreSQL cover create, retry with the same id, edit, void, convert, concurrent numbering, permissions, another company's ids, and the 90-day read-only state.
4. **Device and sync.** Local store, outbox, push, pull, backup, upgrade. *Done when* tests cover traps 1 and 3–9, including offline create, edit, void and discard, a conflict, a lost push reply, and an upgrade retry with no duplicates.
5. **Screens.** *Done when* component tests pass and the full flow works in the running web app at 360×640 and 1440×900.
6. **Print.** *Done when* you have viewed the print output of all four kinds, plus a 40-line document that spans pages.
7. **Reports.** Sales and purchase registers and a VAT summary (output VAT, input VAT, net) for a period, with print and CSV. *Done when* their totals equal the ledger balances in tests.

Run the tests against the throwaway database. A **skipped** database test does not count as passed:

```powershell
./scripts/test-postgres.ps1 start
$env:LEKHABOOK_TEST_PG = 'Host=localhost;Port=5440;Database=postgres;Username=postgres'
dotnet test RudhraLekha.Server.slnf
```

Also build `src/RudhraLekha.App` for `net11.0-android`, which the solution filter leaves out.

After phase 4 and again at the end, get an independent code review covering money calculation, tenant isolation, permissions and sync, and fix the serious findings.

## Final report

Tell the owner, in plain language: what works, the test results including any skipped tests, which platforms and printers were really tested, what the IRD check found, and anything left undone. Attach a print sample of each of the four document kinds.
