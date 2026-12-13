# LekhaBook project review

Review started 12 December 2026 on `main` at `7c1e445`. Verification finished 13 December in Nepal. The review covers the 12 product projects and six test projects in [the solution](../../RudhraLekha.sln). The starting checkout also contained local changes to package versions, startup, publishing and documentation. Those files were included in the local builds and kept intact.

The highest priority was preserving books across permission changes, interrupted sync, retries and overlapping writes. The following findings have regression tests. [Decisions D42–D49](../DECISIONS.md) describe the intended behavior.

## Findings and changes

### High priority

1. **A former member could retain access to cached records.** SQLite could hit a foreign key error while deleting categories before accounts. A cached profile could also restore access after a denial. [Cache removal](../../src/RudhraLekha.Data.Sqlite/SqliteDbContext.cs) now removes dependent rows first in one transaction. A confirmed membership denial also evicts the company from the saved profile. An incomplete company list by itself cannot erase pending work. [Device access tests](../../tests/RudhraLekha.Api.IntegrationTests/DeviceSyncTests.Access.cs) cover permissions, offline reads and stale file references.
2. **A delayed response could affect a different user or company.** [Session changes](../../src/RudhraLekha.Client/SessionService.cs) supersede older login, token refresh and profile responses. [Device sync](../../src/RudhraLekha.Offline/DeviceSyncEngine.cs) binds work to the original user and company. Queue replies must match the claimed record, operation, version and payload. Invalid pages or non-advancing cursors cannot advance a checkpoint. [Session tests](../../tests/RudhraLekha.Application.Tests/SessionServiceTests.Transitions.cs) and [queue tests](../../tests/RudhraLekha.Sync.Tests/LocalBooksStoreTests.Push.cs) exercise interleaved operations.
3. **Concurrent book changes could invalidate an earlier check.** REST and sync use [one writer](../../src/RudhraLekha.Api/Endpoints/BooksWriter.cs). The [company version lock](../../src/RudhraLekha.Data.Postgres/CompanyVersions.cs) now covers reading dependent records, validating a change, assigning versions and committing the audit. Rejections and unchanged replays consume no version. [PostgreSQL tests](../../tests/RudhraLekha.Api.IntegrationTests/ConcurrentBookWritesTests.cs) force overlapping deletes, postings, opening balances and upgrades.
4. **A backup could include records hidden from the exporter or silently lose malformed rows.** A complete export requires export permission and visibility of all included record types. [Snapshot validation](../../src/RudhraLekha.Application/OfflineSnapshot.cs) runs before applying a backup. Local restore remaps identifiers into a separate company. [Online upgrade](../../src/RudhraLekha.Api/Endpoints/CompanyEndpoints.Migration.cs) preserves subsequent online edits during retries. [Upgrade tests](../../tests/RudhraLekha.Api.IntegrationTests/DeviceSyncTests.Upgrade.cs) also cover file transfer.
5. **A lost receipt reply could create another copy.** [Uploads](../../src/RudhraLekha.Api/Endpoints/TransactionEndpoints.Attachments.cs) accept an optional multipart `attachmentId`. The first upload returns 201, an identical replay by that author returns 200 and conflicting reuse returns 409. Older clients can omit the field. [Receipt sync tests](../../tests/RudhraLekha.Api.IntegrationTests/DeviceSyncTests.Receipts.cs) cover dropped replies, deletions and retry behavior. New files have per-user folders. Older shared files remain readable and automatic cleanup leaves them in place, since another account may still reference them.
6. **Concurrent payments could lose a renewal period.** [Payment handling](../../src/RudhraLekha.Api/Endpoints/BillingPayments.cs) serializes renewals per owner. It also checks checkout responses, provider references and amounts before crediting a plan. Provider references were checked against [Khalti ePayment lookup](https://docs.khalti.com/khalti-epayment/) and [eSewa ePay](https://developer.esewa.com.np/pages/Epay). [Billing tests](../../tests/RudhraLekha.Api.IntegrationTests/BillingPaymentTests.cs) use controlled provider responses and PostgreSQL.
7. **A fast first keystroke could change an amount.** In three of ten browser trials, entering `124.75` left `24.75`. The deferred focus handler selected the first digit just before the second arrived. [Keyboard navigation](../../src/RudhraLekha.UI/wwwroot/js/enterNav.js) now selects only an existing balance that is still unchanged and focused. [Regression tests](../../tests/RudhraLekha.UI.Tests/enterNav.test.mjs) reproduce that event order. All ten trials preserved the value after the change.

### Other user-visible fixes

- [Statement imports](../../src/RudhraLekha.Application/Import/ImportMatches.cs) reserve exact matches before applying less specific rules. A single existing entry can no longer hide an unrelated deposit. Resuming a partially saved plan reuses successfully created parties. Upload limits also apply to streams without a known length. See [import tests](../../tests/RudhraLekha.Application.Tests/ImportTests.cs).
- [Ledger forms](../../src/RudhraLekha.UI/Components/BookForm.cs), reports, settings and file capture recheck the active selection when asynchronous work finishes. An existing draft keeps its ID on retry. A new draft gets its own ID. See [transaction forms](../../tests/RudhraLekha.UI.Tests/TransactionFormTests.cs), [ledger navigation](../../tests/RudhraLekha.UI.Tests/LedgerNavigationTests.cs) and [report navigation](../../tests/RudhraLekha.UI.Tests/ReportNavigationTests.cs).
- [Public reports](../../src/RudhraLekha.Web/Services/PublicReportClient.cs) distinguish a missing link from an unavailable service. [Host tests](../../tests/RudhraLekha.Api.IntegrationTests/WebHostTests.cs) exercise status handling through ASP.NET Core middleware. [Download tests](../../tests/RudhraLekha.UI.Tests/download.test.mjs) check generated file data and cleanup after an interrupted click.
- [Browser cleanup](../../src/RudhraLekha.UI/Services/BrowserInterop.cs) handles canceled calls and late imports when the old screen closes. The web host owns sign-out navigation. Initial anonymous visits use a full sign-in page and preserve the return address. During page changes [the reconnect handler](../../src/RudhraLekha.Web/Components/Layout/ReconnectModal.razor.js) uses the [Blazor disconnect API](https://learn.microsoft.com/en-us/aspnet/core/blazor/fundamentals/signalr?view=aspnetcore-10.0#disconnect-blazors-signalr-circuit-from-the-client). [Lifecycle tests](../../tests/RudhraLekha.UI.Tests/BrowserLifetimeTests.cs) cover canceled cleanup and resources that arrive after navigation.
- [Theme tests](../../tests/RudhraLekha.UI.Tests/AccessibilityTests.cs) check small text and button contrast on light and dark surfaces. Dropdown buttons, the company switcher and the settings menu now have accessible names. The loading message uses padding to avoid a 115-pixel document jump in the 960-pixel-high test viewport.

## Structure and measured work

The domain and application projects now share opening balance, posting, validation, mapping and seed rules between the API and device. Contracts define sync limits and [upload rules](../../src/RudhraLekha.Contracts/UploadRules.cs). The shared data project owns ledger and balance queries. SQLite storage is split into focused files for records, backup, queue operations and downloads. The offline project separates access decisions, local backup, online upgrade and attachments. Client request retries share upload handling. The shared UI separates transaction capture from entry submission. MAUI handles native capture and token persistence. The web host owns public route behavior.

| Fixed workload | Before | After | Measurement |
| --- | ---: | ---: | --- |
| 501 distinct accounts with an overlapping row | 501 | 2 | [SQLite SELECTs while staging rows](../../tests/RudhraLekha.Sync.Tests/SyncTests.cs) |
| 4,999 entries with a new party per row | 24,990,001 | 4,999 | [Party list elements visited by the import runner](../../tests/RudhraLekha.Application.Tests/ImportTests.cs) |
| Repeated production code windows | 85 | 27 | Five matching significant lines of C# or Razor, at least 130 characters combined |

The first two counts come from an EF command interceptor and a counted collection. They are reproducible operation counts. Wall-clock performance depends on hardware and data. The last count is a text heuristic that skips whitespace-only lines, standalone braces, imports and line comments. Repeated windows can overlap. Cross-project repeats fell from 20 to 2.

## Verification

| Test suite | Starting cases | Passing cases | Added |
| --- | ---: | ---: | ---: |
| Domain | 143 | 161 | 18 |
| Application and client | 107 | 168 | 61 |
| Data | 4 | 4 | 0 |
| SQLite and sync | 18 | 76 | 58 |
| API and web integration | 132 | 208 | 76 |
| UI | 111 | 219 | 108 |
| **Total .NET** | **515** | **836** | **321** |

All original test case names were present in the final TRX reports. No failures or skips. All nine additional JavaScript tests passed. The six coverage reports measured 10,622 of 13,244 executable lines (80.2%) in 11 non-native projects, merging hits by source file and line, excluding `obj` and migrations. This excludes native MAUI code and JavaScript. The data tests apply migrations to clean stores and check that the SQLite, PostgreSQL books and Identity models have no pending changes.

The Release server build and full Debug and Release builds finished with zero warnings or errors. Both full builds included Android and Windows. The SDK compatibility check compared the public surface of the 11 non-native reference assemblies with the baseline. It cannot verify wire behavior, so HTTP and sync contracts also have integration tests.

### Browser checks

Chromium, Firefox and WebKit used local Debug hosts, a separate throwaway database and synthetic records. Each engine created a business, posted a travel expense with a PNG receipt, reloaded, downloaded the CSV, reopened the entry, compared the receipt bytes, toggled dark mode, signed out and signed back in. All three passed with no uncaught browser exceptions, console errors, failed HTTP responses or external requests in the final journey.

The test checked five views at 375, 768 and 1440 pixels in each engine. There was no horizontal page overflow. The automated axe checks reported no violations in 16 sampled Chromium states and 11 each in Firefox and WebKit. Human checks are still needed for assistive technology, translations and visual changes. There was no committed visual baseline for screenshot comparison.

### Reproduce locally

The local run used the .NET 10.0.405 SDK, Node 26 and the repository's disposable PostgreSQL cluster on port 5440. Use the installed PostgreSQL binary folder for the cluster. Run the following from the repository root in PowerShell with a stopped test cluster.

```powershell
$pgBin = 'C:\Program Files\PostgreSQL\19\bin'
$previousPg = $env:LEKHABOOK_TEST_PG
./scripts/test-postgres.ps1 start -PgBin $pgBin
try {
    $env:LEKHABOOK_TEST_PG = 'Host=localhost;Port=5440;Database=postgres;Username=postgres'
    dotnet build RudhraLekha.Server.slnf -c Release
    if ($LASTEXITCODE) { throw 'Server build failed' }
    dotnet test RudhraLekha.Server.slnf -c Release --no-build --logger trx --results-directory artifacts/review-check
    if ($LASTEXITCODE) { throw 'Tests failed' }
    node --test "tests/RudhraLekha.UI.Tests/*.test.mjs"
    if ($LASTEXITCODE) { throw 'Download tests failed' }
}
finally {
    $env:LEKHABOOK_TEST_PG = $previousPg
    ./scripts/test-postgres.ps1 stop -PgBin $pgBin
}
```

For line coverage, add `--collect "XPlat Code Coverage"` to the test command. For the Windows and Android targets, install the corresponding MAUI workloads and run `dotnet build RudhraLekha.sln -c Debug` and `dotnet build RudhraLekha.sln -c Release`. Local logs and reports for this review are under `artifacts/review-2026-12-12/` and are ignored by Git.

### Remaining checks and limits

- The [current CI workflow](../../.github/workflows/ci.yml) runs Application and Sync tests on ordinary pushes and pull requests. The full server job is tied to the manual IIS option. The JavaScript tests are local. Running the server and download tests independently of packaging would catch regressions earlier.
- Windows and Android were built. The iOS target, physical device camera and scanner, secure storage and real network transitions need platform testing. The browser checks used desktop engines and simulated viewport sizes. They do not cover native WebViews.
- The test environment used PostgreSQL 19 locally. CI uses PostgreSQL 17. No production data, real payment, IIS publication or deployment was involved. Six language resources were checked by automated tests. Translation quality still needs native speakers.
