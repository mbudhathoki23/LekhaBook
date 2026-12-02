# Code Review — Lekha Books (LekhaBook)

*Reviewed 2026-11-28 · .NET 10 (ASP.NET Core API, Blazor Web, .NET MAUI Hybrid), EF Core 10 (PostgreSQL 17 / SQLite), MudBlazor 9.14 · sampled ~50 of 183 C#/Razor files; three verification commands, no test run, no app/API launch*

## Build & verification

| Command | Result | Duration | Key output / error |
|---|---|---:|---|
| `dotnet --info` | **PASS** | <1 s | SDK **10.0.404**, MSBuild 18.9.15; workloads: `android`, `ios`, `maccatalyst`, `maui-windows`, `wasm-tools` |
| `dotnet build LekhaBook.Server.slnf` | **PASS** | **50.7 s** | Build succeeded. **0 warnings, 0 errors**; 15 server/web/test projects |
| `dotnet build LekhaBook.sln` | **PASS** | **102.9 s** | Build succeeded. **0 warnings, 0 errors**; includes `LekhaBook.App` for Android and Windows. iOS is excluded on Windows by the csproj condition |
| `dotnet test` | **NOT RUN** | — | Deliberately skipped: the integration/data tests create and drop PostgreSQL databases. Not run to honour the “do not touch a real database” constraint |

**SDK pin:** `global.json` asks for `10.0.400` with `rollForward: latestPatch`; installed `10.0.404` satisfies it. `Directory.Build.props` sets `TreatWarningsAsErrors=true`, so the clean full build is meaningful.

**Verdict on the build:** green. The green build does **not** mean the offline-first feature works; see the first finding.

## Summary

This is a cleanly layered .NET 10 solution: a pure `Domain`, shared EF model, thin minimal-API endpoints, a shared MudBlazor UI, and a real Identity-based auth/tenant layer. Master-data endpoints and the tenancy model are the strongest parts. The Phase 8 sync work, however, is a vertical slice that was never connected to the app: the MAUI host still reads and writes everything through `ApiDataService`, nothing ever writes the outbox, and the pulled SQLite rows are never read by a page. The sync push endpoint also bypasses the domain rules and per-type permissions that the REST endpoints enforce. Transaction entry has a separate structural problem: the form only offers money accounts, so Payment In/Out and Expense cannot satisfy `PostingRules`, and the server accepts the invalid result anyway. The result builds and looks complete, but the core “offline entry + party ledger” journey is not actually wired end to end.

## Top priorities

1. **Wire the offline write path and the local read path** — the app is still online-only despite the sync engine; the outbox is never written and pulled SQLite rows are never read. → Add a SQLite-backed `IDataService` that writes entity + `Outbox` in one transaction, register it for MAUI, and populate/pull `Company` rows. (`src/LekhaBook.App/MauiProgram.cs:29`, `src/LekhaBook.Client/ClientServiceCollectionExtensions.cs:42`, `src/LekhaBook.App/Services/MauiSyncEngine.cs:133`)
2. **Harden `/sync/push`: validation, per-type permissions, idempotency, audit, and attachment keys** — a member with `transactions.edit` can push arbitrary account ids, negative or 3-decimal amounts, `Void`/`IsDeleted` without delete permission, and can set an attachment `StorageKey` that `GetAttachment` later reads from disk. → Route sync items through the same application services as REST, validate `PostingRules`, check `MasterRules`/`EntryRules` per item, make `(id, operation)` idempotent, audit every row, and never accept `StorageKey` from a client. (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:57`, `:636`, `:682`, `:724`)
3. **Fix pull pagination/checkpointing** — the server caps **each entity type** at `take` but returns the company’s global `LastVersion`; the client then advances its checkpoint and permanently skips rows. → Return the maximum returned row version (or page globally across types) and keep pulling while the server says more rows exist. (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:773`, `:778`, `:857`; `src/LekhaBook.App/Services/MauiSyncEngine.cs:239`)
4. **Make transaction entry obey the posting model** — the form only loads Cash/Bank/Cheque/Wallet accounts for both sides, so Payment In/Out has no party and Expense has no expense head; the server does not call `PostingRules.Validate`, so it silently accepts these invalid postings. → Expose accounts by required role, call `PostingRules.Validate` on create/update/sync, and fix the hardcoded “same day only” edit/delete rules. (`src/LekhaBook.UI/Pages/Transactions/TransactionForm.razor:198`, `src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:871`, `:432`)
5. **Stop treating every 403 as revocation, and fix the Entry Person role** — a permission-denied sync currently wipes the company’s local data and unsynced outbox; Entry Person cannot call sync at all because it lacks `transactions.view`/`transactions.edit`. → Only wipe on an explicit revoked-membership response, and align the role with the endpoints it is meant to use. (`src/LekhaBook.App/Services/MauiSyncEngine.cs:158`, `:231`; `src/LekhaBook.Domain/Permissions.cs:144`)

## Findings by area

### Architecture & structure

**What works:** the dependency direction is right. `LekhaBook.Domain` is pure; `LekhaBook.Data` owns the shared EF model; SQLite and PostgreSQL add only their own tables; the UI depends on `IDataService`, `IAttachmentService`, `ISessionService`; the API is thin. `LekhaBook.Server.slnf` is a good CI affordance. Master endpoints consistently filter by route `companyId` **and** row id, and the authorization policy runs before the body is read (`src/LekhaBook.Api/Security/CompanyAccess.cs:16`, `:42`; `src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:23`).

**The Phase 8 integration is incomplete.** `MauiSyncEngine` is registered (`src/LekhaBook.App/MauiProgram.cs:29`), but the same host registers `ApiDataService` for `IDataService` (`src/LekhaBook.App/MauiProgram.cs:32` → `src/LekhaBook.Client/ClientServiceCollectionExtensions.cs:42`). `ApiDataService` itself says it is the path “until device sync lands” (`src/LekhaBook.Client/ApiDataService.cs:7`). No source file adds to the outbox (`Outbox.Add`/`db.Outbox.Add`); the engine only reads it in `MauiSyncEngine.PushAsync` (`src/LekhaBook.App/Services/MauiSyncEngine.cs:133`) and deletes it during a wipe. Therefore the outbox is always empty, push is always a no-op, and the local SQLite tables are pull-only and unread. The UI still tells the user this is temporary: `src/LekhaBook.UI/Layout/MainLayout.razor:48` (“until sync arrives”) and `src/LekhaBook.UI/Pages/Home.razor:37` (“Entry forms arrive in phase 6”). Those are the clearest evidence that the phase is not wired, not just under-tested.

**No `Company` row is ever pulled or inserted locally.** `UpsertPulledRowAsync` handles only Account, PartyCategory, Transaction and Attachment (`src/LekhaBook.App/Services/MauiSyncEngine.cs:278`). Every synced table has an FK to `Companies` (`src/LekhaBook.Data/LekhaBookDbContext.cs:133`; SQLite `FK_Accounts_Companies_CompanyId` at `src/LekhaBook.Data.Sqlite/Migrations/20261123183713_InitialCreate.cs:163`). On a fresh device the parent row does not exist, so either the first pull fails with a foreign-key error (when SQLite FK enforcement is enabled) or the local database is permanently parentless. No code path creates it.

**Duplicated/dead screens:** `QuickAddSheet` is a route component whose `_showSheet` starts `false` and is never set true (`src/LekhaBook.UI/Pages/Transactions/QuickAddSheet.razor:77`), duplicating most of `TransactionForm`. `PendingSyncEngine` is an unused placeholder (`src/LekhaBook.App/Services/MauiHostServices.cs:34`).

### Correctness & risk — offline sync

**Pull pagination can silently lose rows (high).** `SyncPull` caps *each* entity type at `take` (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:773`, `:778`, `:798`, `:818`, `:838`) but computes `latest` from the company counter, not from the returned rows (`:857`–`:868`). The client accepts `LatestVersion` as the next `since` (`src/LekhaBook.App/Services/MauiSyncEngine.cs:239`). If a company has, say, 600 changed accounts and `take=500`, the server returns 500 rows and `latest=company.LastVersion`; the client sees `rows.Count == take`, loops with `since=latest`, gets zero rows, and the remaining 100 accounts are never fetched. The same happens when one type exceeds the cap while other types add enough rows to reach `take`.

**Push bypasses domain rules and permissions (high).** `/sync/push` is guarded only by `RequirePermission(Permission.TransactionsEdit)` (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:57`). Inside `ApplySyncItemAsync` (`:636`):

- Transactions are deserialized straight into the entity and added/updated (`:666`, `:682`–`:717`). There is no `PostingRules.Validate`, no check that the From/To accounts exist in the company, no 2-decimal/max-amount check, no date-lock check, and no per-type permission check (`MasterRules.TransactionPermission`). A user with only `transactions.edit` can create a Payment In even if they lack `payments_in.create`, can set `Status=Void` or `IsDeleted=true` without `transactions.delete`, and can reference another company’s account id.
- Party categories and attachments are also accepted without field validation (`:646`–`:659`, `:721`–`:734`). `Attachment.ContentType`, `SizeBytes`, `StorageKey` and `TransactionId` are all client-controlled.
- No `AuditLog` rows are written for sync writes. The normal endpoints audit every write, but `SaveWithVersionsAsync` at `:630` is called without any audit entries.
- **Idempotency is not implemented.** `IdempotencyKey` is only echoed in the result (`:642`). A retried create whose first response was lost hits `existing.Version > txn.Version` (`:675`) and becomes a permanent “Conflict”; duplicate categories/attachments return “Duplicate … id” (`:658`, `:733`). The client keeps these outbox items forever (`src/LekhaBook.App/Services/MauiSyncEngine.cs:191`–`:204`).
- **One bad item fails the whole batch.** All items are applied to one `DbContext` and saved once (`:618`–`:631`); an FK violation or duplicate key from one item returns 500 and loses the successful work in that request. The client retries the same batch indefinitely.
- `PushItemResult.Version` is declared but never populated (`:642`), so the client cannot advance the pushed row’s local version; `UpdateLocalVoucherNoAsync` only sets it when non-null (`src/LekhaBook.App/Services/MauiSyncEngine.cs:341`–`:356`).
- The outbox’s `BaseVersion` is never sent or compared. The server trusts the `Version` embedded in the client’s JSON payload, so the documented conflict design (`docs/AGENT_PLAN.md:332`, `:343`) is not what runs.

**Voucher numbers are never made final on the server (high).** For a provisional transaction the server computes a final number (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:690`–`:695`) but never assigns it to `txn.VoucherNo`; `txn.IsProvisionalNo` stays true (`:687`). The client updates only its local row (`src/LekhaBook.App/Services/MauiSyncEngine.cs:185`–`:189`). The next pull copies the server payload back, including `VoucherNo`/`IsProvisionalNo` (the skip list at `src/LekhaBook.App/Services/MauiSyncEngine.cs:324` does not exclude them), so the provisional number returns and other devices never see the final one. The number itself is count-based (`MasterEndpoints.cs:760`–`:765`), not sequence- or lock-based, so two concurrent pushes can get the same number; the index at `src/LekhaBook.Data/LekhaBookDbContext.cs:103` is not unique. REST creates use the GUID as the voucher (`MasterEndpoints.cs:897`) and never assign a real number.

**Conflict handling has no terminal state.** Conflict items increment `Attempts` and keep their `LastError` (`src/LekhaBook.App/Services/MauiSyncEngine.cs:191`–`:204`); nothing ever resolves, dead-letters, or shows a “needs review” list. `SyncInternalAsync` sets `State = Synced` after push/pull regardless of remaining outbox items (`:84`), and `SyncState.Pending` is never set. The status chip therefore says “Online · Synced” while unsynced conflicts remain (`src/LekhaBook.UI/Layout/SyncStatusChip.razor:15`).

**Client/server JSON casing is not pinned.** The server uses default `JsonSerializer.Deserialize` options (`MasterEndpoints.cs:649`, `:666`, `:724`) which are case-sensitive PascalCase; the MAUI engine serializes/deserializes with `JsonSerializerDefaults.Web` (`MauiSyncEngine.cs:30`). There is currently no production outbox writer to expose this, but any Web-style payload would deserialize to default values (empty Guid, null voucher) rather than failing loudly. The sync tests use default serialization, so they mask the mismatch (`tests/LekhaBook.Sync.Tests/SyncTests.cs:95`).

**Sync triggers are incomplete.** `SyncInternalAsync` is called on connectivity change and every five minutes (`MauiSyncEngine.cs:111`–`:116`, `:397`–`:407`), not on app start or after a save; `OnSessionChanged` only refreshes the pending count (`:123`–`:126`). A newly signed-in user can wait five minutes before the first pull. The plan asks for app start and after-save triggers (`docs/AGENT_PLAN.md:340`).

**Local SQLite is treated as one giant upsert.** Pull copies every non-key property via reflection (`MauiSyncEngine.cs:321`–`:332`) and then overwrites the version regardless of a stale local edit (only logs at `:315`). That is acceptable “server wins” polling, but it is incompatible with the documented “keep both versions for review” rule for posted transactions (`docs/AGENT_PLAN.md:349`).

### Correctness & risk — money and transactions

**The server does not enforce the posting rules (high).** `CreateTransaction` calls `ValidateAndCreateTransactionAsync` (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:407`–`:419`, `:871`–`:915`), which checks enum parse, the broad permission and `MasterRules.CheckTransactionCreate` (amount > 0, not future) but never `PostingRules.Validate` (`src/LekhaBook.Domain/PostingRules.cs:61`–`:112`) and never `MasterValidation.Validate(CreateTransactionRequest)` (`src/LekhaBook.Application/MasterValidation.cs:86`–`:110`). Consequences:

- Payment In with two money accounts, Expense with two money accounts, From == To, a deleted account, or a party from another company are all accepted.
- Amounts with more than 2 decimals are accepted by the API; PostgreSQL rounds them silently to `numeric(18,2)` (`src/LekhaBook.Data.Postgres/Migrations/20261123183709_InitialCreate.cs:152`) while SQLite stores the text value, so the two providers disagree.
- Random account ids cause an FK violation and a 500 instead of a 400/409 (`LekhaBookDbContext.cs:96`–`:97`).
- Cross-company account ids are allowed because the FK only checks existence, not `CompanyId`, creating orphan postings in the tenant’s ledger.

**The transaction form cannot produce valid postings (high).** Both pickers load only `GetMoneyAccountsAsync` (`src/LekhaBook.UI/Pages/Transactions/TransactionForm.razor:198`–`:208`; same in `QuickAddSheet.razor:109`–`:118`). `/accounts` deliberately returns only Cash/Bank/Cheque/Wallet (`MasterEndpoints.cs:278`–`:286`, `:974`–`:976`). `PostingRules` requires Party for Payment In/Out, Income for Other Income and Expense for Expense (`PostingRules.cs:24`–`:35`). There is no party picker, no income-head picker and no expense-head picker anywhere in the form, so a user can only choose money → money. Since the server does not validate, the wrong rows save; the party ledger therefore never moves for a normal Payment In/Out.

**Duplicate writes on retry are easy (high).** Every new-record form generates a fresh UUID inside the save method: `src/LekhaBook.UI/Pages/Parties/PartyForm.razor:226`, `src/LekhaBook.UI/Pages/Accounts/AccountForm.razor:179`, `src/LekhaBook.UI/Pages/Transactions/TransactionForm.razor:248`, `src/LekhaBook.UI/Pages/Transactions/QuickAddSheet.razor:127` and `:147`. If the server saves but the response is lost (mobile network is the normal case), the user taps Save again and a second row is created with a different id. The server’s retry protection for parties/accounts (`MasterEndpoints.cs:121`–`:127`, `:312`–`:317`) only works when the *same* id is reused. `CreateTransaction` has no id check at all (`:892`–`:909`); resending the same id would hit the primary key.

**Edit/delete date rules are wrong for every role (medium-high).** `UpdateTransaction` hardcodes `sameDayOnly: true` (`MasterEndpoints.cs:432`), so even an Owner cannot edit a transaction dated yesterday. `DeleteTransaction` calls `CheckTransactionDelete`, which always requires `date == companyToday` (`src/LekhaBook.Domain/MasterRules.cs:146`–`:149`), so nobody can void an older transaction. The actual restriction rules are in `EntryRules.CheckChange` (`src/LekhaBook.Domain/AccessRules.cs:77`–`:113`), which is not called by the API.

**`EntriesEditOthers` is not enforced (medium-high).** `MasterRules.CheckTransactionEdit`/`CheckTransactionDelete` never compare `transaction.CreatedBy` with the member. `EntryRules.CheckChange` implements the ownership check (`AccessRules.cs:95`–`:98`) and the `RestrictSameDayEdits` check based on `CreatedAtUtc` (`:100`–`:104`), but the API bypasses both. A custom role with `payments_in.edit` can edit someone else’s entry even without `entries.edit_others`, and a restricted user can edit a yesterday-created, today-dated entry.

**Balances are correctly computed, not stored (positive).** `Balances` implements opening + debits − credits and excludes voided/deleted rows (`src/LekhaBook.Domain/Balances.cs:35`–`:89`); `BalanceQueries` does the same in SQL (`src/LekhaBook.Data/BalanceQueries.cs:16`–`:47`); `LedgerQueries` filters by company and posted status (`src/LekhaBook.Data/LedgerQueries.cs:33`–`:36`). No balance column exists on `Account` or `Transaction`. The `DatabaseChecks` test explicitly asserts SQL and domain agree (`tests/LekhaBook.Data.Tests/DatabaseChecks.cs:54`–`:70`). This is the design rule working as intended.

**Voided rows are invisible and un-deletable (medium).** `ListTransactions` filters `Status == Posted` (`MasterEndpoints.cs:477`), so voided rows disappear from the list even though the UI has a “Void” badge branch (`src/LekhaBook.UI/Pages/Transactions/TransactionsList.razor:96`). `IsUsedByTransactionsAsync` counts any non-deleted row, including Void (`src/LekhaBook.Data/LedgerQueries.cs:48`–`:52`), so after voiding all entries a party/account still cannot be deleted. The UI says “Delete those first”, but they are already deleted.

### Security & multi-tenancy

**Positive:** membership is enforced by policy against the route `companyId` and the signed-in user (`src/LekhaBook.Api/Security/CompanyAccess.cs:42`–`:60`); reads and writes filter `CompanyId` as well as id (e.g., `MasterEndpoints.cs:76`–`:79`, `:426`, `:467`, `:576`); invitations are single-use, hashed tokens, email-bound (`src/LekhaBook.Api/Endpoints/CompanyEndpoints.cs:278`–`:319`, `src/LekhaBook.Domain/Membership.cs:79`); staff cannot grant more than they hold (`src/LekhaBook.Domain/AccessRules.cs:120`–`:197`). The tenancy integration test walks **every** company route and asserts 403 for outsiders (`tests/LekhaBook.Api.IntegrationTests/TenancyTests.cs:47`–`:81`) — good coverage of a common failure.

**Arbitrary file read via sync-pushed attachment `StorageKey` (high).** Normal uploads generate a safe key (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:544`–`:551`), but `/sync/push` accepts the whole `Attachment` entity from the client, including `StorageKey` (`:721`–`:734`). `GetAttachment` then does `Path.Combine(AppContext.BaseDirectory, "attachments", companyId, attachment.StorageKey ?? id)` (`:582`) and reads it (`:588`). A member with `transactions.edit` can push `StorageKey = "..\\..\\..\\..\\some-file"` or an absolute path, then `GET /api/companies/{companyId}/attachments/{id}` and read it with their chosen `ContentType`. I did not reproduce this against a running API, but the data flow is direct. Fix by never accepting `StorageKey` from clients and by resolving/validating the final path under the company folder.

**Generic 403 wipes local data (high, data loss).** Both push and pull call `WipeCompanyDataAsync` on any 403 (`src/LekhaBook.App/Services/MauiSyncEngine.cs:156`–`:162`, `:229`–`:235`). A 403 is also what `RequirePermission` returns when a member is active but lacks a permission. The wipe deletes the outbox (`:389`), so unsynced entries are permanently lost. Only an explicit “membership revoked” signal (or `/api/me` no longer listing the company) should trigger a wipe; a permission error should surface an error and keep the outbox. The wipe also deletes attachment rows but not the local files on disk (`:374`–`:395`), so revoked photos remain in app storage.

**Entry Person cannot use the entry/sync path (high).** `RoleTemplates.EntryPerson` grants per-type create/view/edit/delete and `accounts.view`/`accounts.adjust` but not `transactions.view` or `transactions.edit` (`src/LekhaBook.Domain/Permissions.cs:144`–`:154`). Every transaction list/get/ledger endpoint requires `TransactionsView` (`MasterEndpoints.cs:44`–`:46`) and create/update plus sync push require `TransactionsEdit` (`:47`, `:57`); the transaction list also hides its Add button (`src/LekhaBook.UI/Pages/Transactions/TransactionsList.razor:113`). The role is therefore unable to list, add, or sync the entries it is explicitly designed to enter, and its first pull is 403 → local wipe.

**Per-type permissions are bypassed by sync (high).** The REST endpoints check `MasterRules.TransactionPermission(type, action)` (`MasterEndpoints.cs:432`, `:453`, `:880`); the sync handler checks none. A custom role granted only `transactions.edit` can create/edit any transaction type through sync.

**Access-token handling (medium, smaller).** `LekhaBookApi.RefreshAsync` checks `_tokens` after acquiring the lock and then dereferences `_tokens!` (`src/LekhaBook.Client/LekhaBookApi.cs:63`–`:68`); if another request refreshed and failed, setting `_tokens = null`, the waiter gets a `NullReferenceException`. `SendContentAsync` retries by reusing the same `HttpContent` instance (`:154`–`:160`); a consumed upload stream cannot be re-sent, so an upload that gets a 401 cannot retry. These are edge conditions, not auth bypasses.

**Proxy/TLS note (low).** The web auth cookie uses `CookieSecurePolicy.SameAsRequest` (`src/LekhaBook.Web/Program.cs:33`) and the binding cookie uses `Secure = http.Request.IsHttps` (`src/LekhaBook.Web/Services/WebSession.cs:48`). Behind a TLS-terminating proxy without `UseForwardedHeaders`, neither is marked `Secure`. `docs/DECISIONS.md` D4 acknowledges forwarded-header configuration, but it is not in the code.

### Maintainability

- **Stale phase text in the UI:** `src/LekhaBook.UI/Pages/Home.razor:32`–`:37` shows disabled quick-entry buttons and “Entry forms arrive in phase 6”; `src/LekhaBook.UI/Layout/MainLayout.razor:48` still says data “need[s] a connection until sync arrives”. These are user-visible contradictions of the current commit.
- **No-op attachment actions:** the transaction form’s View/Delete buttons are `Task.CompletedTask` (`src/LekhaBook.UI/Pages/Transactions/TransactionForm.razor:348`–`:350`). Delete calls an endpoint that does not exist (`src/LekhaBook.Client/ApiDataService.cs:111` vs `src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:51`–`:54`). `docs/DECISIONS.md:20` (D16) claims `DELETE /attachments/{id}` exists.
- **Camera/gallery are unimplemented:** `ApiAttachmentService.CapturePhotoAsync`/`PickAsync` only return an error string (`src/LekhaBook.Client/ApiDataService.cs:86`–`:90`), and the MAUI host uses that same service (`src/LekhaBook.Client/ClientServiceCollectionExtensions.cs:43`). Only browser `<InputFile>` upload works.
- **Two transaction forms:** `QuickAddSheet` duplicates `TransactionForm` but is unreachable because `_showSheet` is never set (`QuickAddSheet.razor:77`). It also creates two different UUIDs per save (`:127`, `:147`).
- **Domain rules duplicated:** `MasterRules` and `EntryRules` both map transaction types to permissions and date rules; the API uses `MasterRules`, the domain tests/UI use parts of both. `EntriesEditOthers` exists only in the unused path. Unifying on one rule set would prevent the divergences above.
- **Contract drift:** `UpdateTransactionRequest.Status` is ignored by `UpdateTransaction` (`src/LekhaBook.Contracts/MasterContracts.cs:122`–`:132`), and `TransactionDto` has no `VoucherNo`/`IsProvisionalNo` even though the UI imports them from the ledger (`MasterContracts.cs:80`–`:94`). `MasterValidation.VoucherNoMax` is 50 (`src/LekhaBook.Application/MasterValidation.cs:21`) while the DB column is 40 (`LekhaBookDbContext.cs:93`).
- **`UpdatedOnDevice` is always cleared:** `SaveWithVersionsAsync` sets it to null on every API write (`src/LekhaBook.Data.Postgres/CompanyVersions.cs:36`), even though the column is defined as “Device that made the last change” (`src/LekhaBook.Domain/Entities.cs:29`). The sync path never sets it either.
- **Audit actor lost on edit:** `ApplyTransactionEdit` calls `Audit(db, null, ...)` (`src/LekhaBook.Api/Endpoints/MasterEndpoints.cs:928`), so the audit row for an edit has no `UserId`. Sync writes have no audit row at all.
- **Wipe query can exceed SQLite’s parameter limit** if a company has many attachments: `attachmentIds.Contains(f.AttachmentId)` (`MauiSyncEngine.cs:385`–`:387`) builds one parameter per id.

### Performance

- **Transaction list and ledger are unbounded.** `ListTransactions` loads every posted transaction for the company (`MasterEndpoints.cs:490`), then the UI filters/sorts in memory (`TransactionsList.razor:117`–`:142`). `GetLedgerAsync` explicitly loads all rows for an account (`src/LekhaBook.Data/LedgerQueries.cs:32`–`:36`). A few years of entries will make the list, the dashboard and the party statement slow on a phone. Add paging (`take`/`before`) before the data grows.
- **Attachments are read whole into memory:** `File.ReadAllBytesAsync` in `GetAttachment` (`MasterEndpoints.cs:588`); `Results.File(path, ...)` streams instead.
- **Sync pull issues four separate top-`take` queries** (`MasterEndpoints.cs:778`–`:855`); fine at small scale, but a global ordered page across entity types would both fix the correctness bug and make the cost predictable.
- **`PushAsync` does an O(n²) lookup** (`outboxItems.FirstOrDefault` inside the result loop, `MauiSyncEngine.cs:177`). The outbox is small today, but the batch size is unbounded.

### Domain-specific (bookkeeping / offline UX)

- **Sign convention is documented and implemented consistently:** debit positive, party positive = To Receive; `Money.Format` uses lakh grouping and `Rs.` (`src/LekhaBook.UI/Formatting/Money.cs:11`–`:25`). This matches D2. The problem is not the convention; it is that the transaction form cannot select the right accounts to exercise it.
- **Opening balances are stored on the account, not as transactions.** That is allowed by D8 and is reflected in `Balances.SignedOpening`/`OpeningEquity` (`src/LekhaBook.Domain/Balances.cs:35`, `:95`). But opening dates are not checked against the future for unrestricted users, so a future-dated opening is included in today’s balance.
- **The transactions list “Total” is not a real ledger total.** It sums Payment In/Other Income positive and everything else negative (`src/LekhaBook.UI/Pages/Transactions/TransactionsList.razor:144`–`:145`), so a transfer counts as an outflow and the number is not “cash + bank”. Label it or remove it.
- **BS dates / NPR display:** the company model has `Calendar` and `FiscalYearStartMonth`, but the UI date pickers and lists are AD-only (`TransactionForm.razor:70`). D2 says BS is the default. This may be a planned phase-10 gap, but it is not marked as such in the UI.
- **Voided entries disappear** from the transaction list (see above), which is surprising for an accounting app and makes the “Void” badge unreachable.

### Tooling & hygiene

- **CI never runs on this repository’s default branch.** `.github/workflows/ci.yml:5` and `:7` trigger on `master`; the checkout is `main` (`origin/HEAD -> origin/main`). No push to `main` runs the workflow.
- **CI would fail even if triggered.** It runs on `ubuntu-latest` (`ci.yml:11`) and does a full `dotnet restore`/`dotnet build` (`:36`–`:39`). `LekhaBook.App` always targets `net10.0-android` (`src/LekhaBook.App/LekhaBook.App.csproj:6`), and the ubuntu runner has no MAUI workload, so the build should fail with `NETSDK1147` (workload missing). Use `dotnet build LekhaBook.Server.slnf` for the Linux job, or split a Windows MAUI job.
- **Builds are clean:** `TreatWarningsAsErrors` is on (`Directory.Build.props:7`), and both builds reported 0 warnings/0 errors.
- **Tests exist but the risky surface is untested.** 97 `[Fact]`/`[Theory]`/`[PostgresFact]` attributes across six test projects. Domain tests are the strongest (Balances 8, PostingRules 8, AccessRules 24, MasterRules 6). The gaps are more important: there are **no tests for `/transactions` endpoints**, **no tests for `/sync/push` or `/sync/pull`**, **no tests for attachments**, and **no tests for `MauiSyncEngine`**. `MasterDataTests` says transactions are inserted directly because “transactions get their own endpoints in phase 6” (`tests/LekhaBook.Api.IntegrationTests/MasterDataTests.cs:284`–`:303`), which is now stale. `SyncTests` is a table-level simulation: it inserts/removes outbox rows and copies the wipe logic into the test (`tests/LekhaBook.Sync.Tests/SyncTests.cs:13`–`:22`, `:405`–`:416`); it never calls the API or the engine, so it cannot catch the pagination, idempotency, voucher or JSON bugs above. Integration tests skip without `LEKHABOOK_TEST_PG` (`tests/Shared/TestPostgres.cs`), and the only UI test is `EnterNavFormTests` (37 lines).
- **No committed build artifacts or secrets were found;** `bin/`, `obj/`, `*.db`, `appsettings.Development.json` and `.dev/` are ignored. `dotnet-tools.json` pins `dotnet-ef`; `global.json` pins the SDK.

## Smaller things

- `PartyForm`/`AccountForm`/`TransactionForm` generate a new UUID per Save, defeating the documented idempotent retry (`PartyForm.razor:226`, `AccountForm.razor:179`, `TransactionForm.razor:248`).
- Sync push no-ops when there are no outbox items (`MauiSyncEngine.cs:138`), but pull still runs; good. The reverse (pull rows with no `Company` row) is the problem above.
- `PullAsync` returns without saving a checkpoint when `pulledRows.Count == 0` (`MauiSyncEngine.cs:247`), so an advanced `latest` is not recorded until the next non-empty pull.
- `SyncStatusChip` labels “Online · Synced” based on `State`, not `PendingCount` (`SyncStatusChip.razor:9`–`:17`); it should derive Pending from the count.
- `MainLayout` shows an unconditional Add-transaction FAB (`MainLayout.razor:27`–`:29`) even for users who cannot edit transactions.
- The API returns 409 “Invalid transaction” for permission and validation failures (`MasterEndpoints.cs:412`–`:416`, `:874`–`:889`), so the UI shows a generic conflict rather than a field error or 403.
- `CreateTransaction` writes a GUID into `VoucherNo` (`MasterEndpoints.cs:897`); use the numbering service (once it is correct) or mark it provisional.
- `GetAttachment`/`ListAttachments` expose `StorageKey` in `AttachmentDto` (`MasterEndpoints.cs:605`–`:606`), leaking internal keys; the client does not need them.
- `CreateAttachment` trusts the multipart `ContentType` and only checks the extension list (`MasterEndpoints.cs:522`–`:526`); no magic-byte check and no request-size limit before `ReadFormAsync` (`:515`).
- Uploaded files live under `AppContext.BaseDirectory/attachments` (`MasterEndpoints.cs:545`), which is deployment-local and disappears on redeploy/container replacement; D16 promises object storage later, but nothing cleans up soft-deleted files.
- `CreateAttachment` never sets `AccountId` (party photos) despite `Account.PhotoAttachmentId` and `Attachment.AccountId` existing (`LekhaBookDbContext.cs:113`, `MasterEndpoints.cs:554`–`:565`).
- `Invite` allows multiple open invitations to the same email (`CompanyEndpoints.cs:211`–`:262`); harmless but noisy.
- `UpdateMember` writes no `AuditLog` row (`CompanyEndpoints.cs:169`–`:172`); permission changes are security-sensitive.
- `CompanyAccess` caches membership per request but the handler runs for both the group and endpoint policies; harmless because of the cache.
- `LekhaBookApi.SendContentAsync` cannot retry a consumed stream (`LekhaBookApi.cs:154`); `RefreshAsync` has a null race (`:63`–`:68`).
- `SessionService` catches all storage/navigation failures in an `async void` event handler (`SessionService.cs:32`–`:42`); acceptable, but it makes sign-out failures silent.
- `WebSession` binding cookie is `Secure` only when `Request.IsHttps` (`WebSession.cs:48`); set it from configuration in production.
- `Payroll`/`Reports`/`Settings` pages are not part of this review; see “What I didn’t cover”.

## What I didn't cover

I read the server endpoints, the domain rules, the two EF contexts and migrations, the client API/session layer, the MAUI sync engine, the main transaction/party/account forms, and the tests. I did **not**:

- run `dotnet test` (would create/drop PostgreSQL databases), start the API or web app, or deploy anything;
- run the MAUI app on Windows/Android or exercise the camera/gallery flow;
- log in to the reference app (`my.karobarapp.com`); Phase 1 is read-only and irrelevant to this pass;
- inspect every Razor page, CSS, branding asset or the full migration history; ~50 of 183 C#/Razor files were sampled, biased toward the sync, money, auth and test surfaces;
- perform a runtime security test of the attachment path-traversal hypothesis, a load test, or a dependency/CVE scan;
- validate BS date conversion or Nepali localization beyond noting the AD-only UI.

The report intentionally does not claim the app “works offline” or that the sync is production-ready; the build is green, but the runtime wiring described in the top priorities is absent.
