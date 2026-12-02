# Lekha Books

<img src="src/LekhaBook.UI/wwwroot/branding/lekha_books_logo.png" alt="Lekha Books" width="360" />

The shared [brand assets and usage notes](docs/branding/README.md) cover the web and native apps.

Mobile-first bookkeeping for **party ledgers, bank accounts and petty cash**, with photo/PDF proof attached to entries.

- **Android, iOS and Windows app** (.NET MAUI Blazor Hybrid) that works offline on SQLite and syncs when online.
- **Web app** (Blazor Server, online-only) sharing the same screens.
- **API** (ASP.NET Core) backed by PostgreSQL.

Key capabilities include BS & AD calendars, 6 languages (English, Nepali, Bengali, Arabic with RTL, Chinese, Japanese), role-based staff permissions, live shared statement links, CSV/Excel/PDF import, backup/restore, and cloud billing plans.

The build plan is in [docs/AGENT_PLAN.md](docs/AGENT_PLAN.md), architecture decisions in [docs/DECISIONS.md](docs/DECISIONS.md), production playbook in [docs/PRODUCTION_AND_MONETIZATION.md](docs/PRODUCTION_AND_MONETIZATION.md), and the reference-app review in [docs/discovery/](docs/discovery/00-summary.md).

## Projects

| Project | What it is |
|---|---|
| `src/LekhaBook.UI` | Razor class library with **all** pages, layout, localization, and styles, shared by the app and the web |
| `src/LekhaBook.App` | .NET MAUI Blazor Hybrid host: Android, iOS, Windows |
| `src/LekhaBook.Web` | Blazor Web App host for browsers (interactive server) |
| `src/LekhaBook.Api` | ASP.NET Core API: auth, sync, attachments, reports, import, billing |
| `src/LekhaBook.Client` | Typed HTTP client, token handling, and server connectivity helpers |
| `src/LekhaBook.Offline` | Offline-first SQLite services, sync engine, backup, and local-to-cloud upgrade |
| `src/LekhaBook.Domain` | Entities and business rules |
| `src/LekhaBook.Contracts` | DTOs shared by the API and clients |
| `src/LekhaBook.Application` | Use cases, report calculations, import parsing, and validation |
| `src/LekhaBook.Data` | EF Core model shared by both databases, plus balance queries |
| `src/LekhaBook.Data.Sqlite` | Device database (EF Core SQLite) and sync outbox |
| `src/LekhaBook.Data.Postgres` | Server database (EF Core Npgsql) and migrations |
| `tests/*` | Unit, UI (bUnit), sync-simulation, database, and API integration tests |

The UI talks to the device or server only through interfaces in `LekhaBook.UI/Services` (`IDataService`, `IAttachmentService`, `IPlatformInfo`, `IConnectivityService`, `ISyncService`, `ISessionService`, etc.). Each host registers its own implementations.

## Prerequisites

- **.NET 10 SDK** (10.0.400 or later; see `global.json`)
- MAUI workloads: `dotnet workload install maui-android maui-windows` (and `maui-ios` on a Mac)
- **Android:** Android SDK + an emulator (Android Studio's Device Manager) or a USB-connected phone
- **iOS:** a Mac with Xcode and an Apple developer account (pair from Visual Studio or build on the Mac)
- **PostgreSQL** 16+: either a local install, or Docker Desktop with `docker compose up -d`

## Local database (PostgreSQL)

Do this once per machine. Choose your own password for the `lekhabook` role. It stays in your local user-secrets store and never goes in the repo.

**Easiest:** run the setup script from the repo folder. It asks for the password with hidden input; add `-CreateRole` the first time to also create the role:

```powershell
./scripts/set-dev-database.ps1 -CreateRole
```

Or do the same steps by hand:

1. Create a login role that can create databases (the tests create and drop a fresh database each run). You'll be asked for the `postgres` password:

   ```powershell
   & "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h localhost -U postgres -c "CREATE ROLE lekhabook LOGIN CREATEDB PASSWORD 'your-dev-password';"
   ```

2. Store the connection string as a user secret. `LekhaBook.Api` and `LekhaBook.Data.Tests` share it:

   ```powershell
   dotnet user-secrets set "ConnectionStrings:LekhaBook" "Host=localhost;Port=5432;Database=lekhabook;Username=lekhabook;Password=your-dev-password" --project src/LekhaBook.Api
   ```

3. Check it: `dotnet test tests/LekhaBook.Data.Tests` should report the PostgreSQL test as passed, not skipped. Running the API in Development creates the `lekhabook` database and applies migrations automatically.

To run only the PostgreSQL tests against some other server (for example a throwaway one), set `LEKHABOOK_TEST_PG` to a connection string whose user has `CREATEDB`. It takes priority over the user secret.

**Throwaway test server, no password needed.** This uses the installed PostgreSQL binaries and keeps its own data folder under `%LOCALAPPDATA%\LekhaBook\test-postgres`, listening on `localhost:5440` only (pass `-PgBin "C:\Program Files\PostgreSQL\19\bin"` if using PostgreSQL 19):

```powershell
./scripts/test-postgres.ps1 start
$env:LEKHABOOK_TEST_PG = 'Host=localhost;Port=5440;Database=postgres;Username=postgres'
dotnet test
./scripts/test-postgres.ps1 stop
```

Without either setting, the database tests show as **skipped** (not failed).

**The API needs a database to start.** Without `ConnectionStrings:LekhaBook` it stops with a message pointing here. To try it quickly against the throwaway test server (test data only), run `$env:ConnectionStrings__LekhaBook = 'Host=localhost;Port=5440;Database=lekhabook;Username=postgres'` in the same shell, then `dotnet run --project src/LekhaBook.Api`.

**API sign-in (development).** Register and sign in with `POST /api/auth/register` and `POST /api/auth/login` (email + password). Then send `Authorization: Bearer <accessToken>`. The full list is in the OpenAPI document at `/openapi/v1.json` (interactive Swagger UI at `/swagger` in Development).

With Docker instead, `docker compose up -d` starts PostgreSQL on port **5433** (user `lekhabook`, password `lekhabook_dev`). Use `Port=5433` in the connection string.

**Migrations** (run from the repo root after changing the model; `dotnet tool restore` installs `dotnet-ef`):

```powershell
dotnet ef migrations add <Name> --project src/LekhaBook.Data.Postgres --startup-project src/LekhaBook.Data.Postgres
dotnet ef migrations add <Name> --project src/LekhaBook.Data.Sqlite --startup-project src/LekhaBook.Data.Sqlite
```

Always add a migration to **both** projects. The app applies SQLite migrations on start.

## Open the project

### Visual Studio 2026 (v18)

1. Install the **.NET Multi-platform App UI** and **ASP.NET and web development** workloads.
2. Open `LekhaBook.sln`.
3. To run the web stack: set `LekhaBook.Web` as startup project (it auto-starts the API in Development), or configure **Multiple startup projects** for `LekhaBook.Api` and `LekhaBook.Web`.
4. To run the app: set `LekhaBook.App` as the startup project, pick **Windows Machine** or an Android emulator in the target dropdown, and press F5.

### VS Code

1. Open the folder and install the recommended extensions (C# Dev Kit, .NET MAUI).
2. **Run and Debug** → choose **API**, **Web**, or **API + Web**.
3. For the app, pick a device with the .NET MAUI status-bar item, then start debugging `LekhaBook.App`.

### Command line

```powershell
dotnet build LekhaBook.sln
dotnet test LekhaBook.sln
```

Running the web app also starts the API (D37), so this is enough for both:

```powershell
dotnet run --project src/LekhaBook.Web --launch-profile http
```

The API by itself, for the MAUI app or to debug it:

```powershell
dotnet run --project src/LekhaBook.Api --launch-profile http
```

```powershell
dotnet build src/LekhaBook.App -t:Run -f net10.0-windows10.0.19041.0
```

```powershell
dotnet build src/LekhaBook.App -t:Run -f net10.0-android
```

| Host | URL |
|---|---|
| API | http://localhost:5050 (health: `/health`, readiness: `/health/ready`, Swagger: `/swagger`, OpenAPI: `/openapi/v1.json`) |
| Web | http://localhost:5121 |

**Signing in from the apps (development).** Both clients call the API on `http://localhost:5050`:
- **Web:** `Api:BaseUrl` (default `http://localhost:5050/`). Sign up at http://localhost:5121/signup. If no API answers there, the web app starts one that stops when it does; its breakpoints are hit only when you start it yourself (set `Api:AutoStart` to `false`).
- **App:** Debug builds call `http://10.0.2.2:5050/` on the Android emulator (the host PC) and `http://localhost:5050/` on Windows. Plain HTTP is allowed only to those hosts (`Platforms/Android/Resources/xml/network_security_config.xml`).
- Put any test accounts you create in `.dev/test-accounts.md`, which is gitignored.

## Publishing & Deployment

**Published builds** (D36) call `https://api.lekhabooknepal.com/`: Release builds of the app (override with `-p:ApiBaseUrl=...`), and the web app when running in Production (`src/LekhaBook.Web/appsettings.Production.json`, or the `Api__BaseUrl` environment variable).

**Production UI hardening:** Published (`Release` / non-`Development`) builds disable Swagger/OpenAPI on the API by default, block browser right-click context menus and DevTools shortcuts across Web & MAUI (`src/LekhaBook.UI/wwwroot/js/productionGuard.js`), and natively disable WebView2 DevTools/context menus on Windows Release builds. On Web, right-clicking navigation menu items displays a custom single-action **Open in new tab** menu. Local `Debug` + `Development` builds keep right-click and DevTools enabled.

**Build release artifacts** (outputs to `artifacts/release-<version>/`, which is gitignored):

```powershell
# API and Web only
./scripts/publish-release.ps1 -Version "1.0.0" -SkipAndroid -SkipWindows

# Full release (API, Web, Windows, and Android AAB)
./scripts/publish-release.ps1 -Version "1.0.0" -BuildNumber 1
```

**Deployment targets:**
- **Windows IIS (automated):** See [IIS deployment](deploy/iis/README.md) for automated updates to `lekhabooknepal.com` and `api.lekhabooknepal.com` from GitHub Actions releases.
- **Linux VPS / Docker + Caddy:** See [deploy/docker-compose.prod.yml](deploy/docker-compose.prod.yml) and [docs/PRODUCTION_AND_MONETIZATION.md](docs/PRODUCTION_AND_MONETIZATION.md). Copy `deploy/.env.example` to `deploy/.env` (gitignored) before launching.

## Additional Notes

**Android emulator:** the dev PC has an AVD named `LekhaBook_Pixel` (Pixel 7, Android 36, x86_64). Start it, then deploy:

```powershell
& "$env:LOCALAPPDATA\Android\Sdk\emulator\emulator.exe" -avd LekhaBook_Pixel
```

**Shared report links** (D24). "Share" on a party or account statement makes a public link whose address comes from `PublicSite:BaseUrl` on the API. There is no default: set it to the address where the web app is deployed, or no links can be made. To try them locally, start the API from a shell with:

```powershell
$env:PublicSite__BaseUrl = 'http://localhost:5121'
```

**iOS** is only part of the build on a Mac, or when you ask for it: `dotnet build src/LekhaBook.App -f net10.0-ios -p:IncludeIos=true` (needs a paired Mac).

`LekhaBook.Server.slnf` is a solution filter without the MAUI app, for machines or CI runners without the mobile workloads.

## License

Proprietary — All Rights Reserved. Copyright © 2026 Lekha Books (LekhaBook Nepal). See [LICENSE](LICENSE) for details.
