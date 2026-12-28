# Rudhra Lekha

<img src="src/RudhraLekha.UI/wwwroot/branding/rudhra_lekha_logo.png" alt="Rudhra Lekha" width="360" />

The shared [brand assets and usage notes](docs/branding/README.md) cover the web and native apps.

Mobile-first bookkeeping for **party ledgers, bank accounts and petty cash**, with photo/PDF proof attached to entries.

The Android app saves books and pending changes to SQLite first. With a connected account, it uploads changes through the API when the server is reachable and downloads updates made on other devices. The first setup (account and company) needs internet; after that the app works offline. Books that were started earlier without an account stay on the device and can be connected with the in-app upgrade. The same app can also be built for iOS and Windows.

The web app reads and writes through the API. Its sign-in and Settings screens offer the Android APK download.

The build plan is in [docs/AGENT_PLAN.md](docs/AGENT_PLAN.md), architecture decisions in [docs/DECISIONS.md](docs/DECISIONS.md), production playbook in [docs/PRODUCTION_AND_MONETIZATION.md](docs/PRODUCTION_AND_MONETIZATION.md), and the reference-app review in [docs/discovery/](docs/discovery/00-summary.md).

## Projects

| Project | What it is |
|---|---|
| `src/RudhraLekha.UI` | Razor class library with **all** pages, layout, localization, and styles, shared by the app and the web |
| `src/RudhraLekha.App` | Offline-first .NET MAUI Blazor Hybrid app for Android, iOS, and Windows |
| `src/RudhraLekha.Web` | Combined ASP.NET Core host for the Blazor Web app and API |
| `src/RudhraLekha.Api` | API routes for auth, sync, attachments, reports, import, and billing. Also runnable separately for development. |
| `src/RudhraLekha.Client` | Typed HTTP client, token handling, and server connectivity helpers |
| `src/RudhraLekha.Offline` | Offline-first SQLite services, sync engine, backup, and local-to-cloud upgrade |
| `src/RudhraLekha.Domain` | Entities and business rules |
| `src/RudhraLekha.Contracts` | DTOs shared by the API and clients |
| `src/RudhraLekha.Application` | Use cases, report calculations, import parsing, and validation |
| `src/RudhraLekha.Data` | EF Core model shared by both databases, plus balance queries |
| `src/RudhraLekha.Data.Sqlite` | Device database (EF Core SQLite) and sync outbox |
| `src/RudhraLekha.Data.Postgres` | Server database (EF Core Npgsql) and migrations |
| `tests/*` | Unit, UI (bUnit), sync-simulation, database, and API integration tests |

The UI talks to the device or server only through interfaces in `RudhraLekha.UI/Services` (`IDataService`, `IAttachmentService`, `IPlatformInfo`, `IConnectivityService`, `ISyncService`, `ISessionService`, etc.). Each host registers its own implementations.

## Prerequisites

- **.NET 11 SDK** (11.0.101 or a later 11.0.1xx patch)
- **Visual Studio** users need Visual Studio 2026 18.13 or later for SDK 11.0.101.
- MAUI workloads: `dotnet workload install maui-android maui-windows` (and `maui-ios` on a Mac)
- **Android:** Android SDK Platform 37 and an emulator (Android Studio's Device Manager) or a USB-connected phone
- **iOS:** a Mac with Xcode and an Apple developer account (pair from Visual Studio or build on the Mac)
- **Legacy server projects only** use PostgreSQL 16+ (local install or Docker).

## Legacy server development (PostgreSQL)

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

2. Store the connection string as a user secret. `RudhraLekha.Api` and `RudhraLekha.Data.Tests` share it:

   ```powershell
   dotnet user-secrets set "ConnectionStrings:LekhaBook" "Host=localhost;Port=5432;Database=lekhabook;Username=lekhabook;Password=your-dev-password" --project src/RudhraLekha.Api
   ```

3. Check it: `dotnet test tests/RudhraLekha.Data.Tests` should report the PostgreSQL test as passed, not skipped. Running the API in Development creates the `lekhabook` database and applies migrations automatically.

To run only the PostgreSQL tests against some other server (for example a throwaway one), set `LEKHABOOK_TEST_PG` to a connection string whose user has `CREATEDB`. It takes priority over the user secret.

**Throwaway test server, no password needed.** This uses the installed PostgreSQL binaries and keeps its own data folder under `%LOCALAPPDATA%\LekhaBook\test-postgres`, listening on `localhost:5440` only (pass `-PgBin "C:\Program Files\PostgreSQL\19\bin"` if using PostgreSQL 19):

```powershell
./scripts/test-postgres.ps1 start
$env:LEKHABOOK_TEST_PG = 'Host=localhost;Port=5440;Database=postgres;Username=postgres'
dotnet test
./scripts/test-postgres.ps1 stop
```

Without either setting, the database tests show as **skipped** (not failed).

Run `dotnet run --project src/RudhraLekha.Web --launch-profile http` after configuring `ConnectionStrings:LekhaBook`. The same process serves the Web app at `http://localhost:5121/` and the API at `http://localhost:5121/api/version`. To use the throwaway test server, set `$env:ConnectionStrings__LekhaBook = 'Host=localhost;Port=5440;Database=lekhabook;Username=postgres'` in the same shell.

**API sign-in (development).** Register and sign in with `POST /api/auth/register` and `POST /api/auth/login` (email + password). Then send `Authorization: Bearer <accessToken>`. The full list is in the OpenAPI document at `/openapi/v1.json` (interactive Swagger UI at `/swagger` in Development).

With Docker instead, `docker compose up -d` starts PostgreSQL on port **5433** (user `lekhabook`, password `lekhabook_dev`). Use `Port=5433` in the connection string.

**Migrations** (run from the repo root after changing the model; `dotnet tool restore` installs `dotnet-ef`):

```powershell
dotnet ef migrations add <Name> --project src/RudhraLekha.Data.Postgres --startup-project src/RudhraLekha.Data.Postgres
dotnet ef migrations add <Name> --project src/RudhraLekha.Data.Sqlite --startup-project src/RudhraLekha.Data.Sqlite
```

Always add a migration to **both** projects. The app applies SQLite migrations on start.

## Open the project

### Visual Studio 2026 (v18)

1. Install the **.NET Multi-platform App UI** workload.
2. Open `RudhraLekha.sln`.
3. Choose **Rudhra Lekha Offline** from the launch profiles, select an Android device or emulator, and press F5.

### VS Code

1. Open the folder and install the recommended extensions (C# Dev Kit, .NET MAUI).
2. Pick a device with the .NET MAUI status-bar item, then start **Rudhra Lekha Offline** in **Run and Debug**.

### Command line

```powershell
dotnet build src/RudhraLekha.App -t:Run -f net11.0-android
```

## Publish the Android APK

```powershell
./scripts/publish-release.ps1 -Version "1.0.0" -BuildNumber 1
```

The publish creates `RudhraLekha.apk` and `RudhraLekha-Signed.apk` in `artifacts/release-1.0.0/android/`. Use the signed file to install the app. GitHub Actions uploads both files on pushes to `main` and pull requests.

To publish the combined Web host with the signed APK download, add `-IncludeServer` to the same command and use the published Web output. Without a bundled APK, the download endpoint uses `AndroidDownload:Url`. The Release app and the production Web configuration use `https://lekhabooknepal.com/`.

## Publish to IIS

The Web `FolderProfile` publishes the combined host to `C:\Projects\Deploy\DeployLekhaBook\Patch` and pushes the patch to trigger the IIS deployment on the YentraTech runner. That workflow prepares the production database and checks both the Web and API before completing. For a publish that should stay local, set `PushDeploymentPatch=false`.

The API workflow verifies the configured `lekhabook` PostgreSQL connection, applies pending bookkeeping and Identity migrations, and checks readiness before accepting the new IIS release. Store the production connection in the API repository's `LEKHABOOK_CONNECTION_STRING` secret or in the VM-local settings file documented by the API deployment repository.

## Additional Notes

**Android emulator:** the dev PC has an AVD named `LekhaBook_Pixel` (Pixel 7, Android 36, x86_64). Start it, then deploy:

```powershell
& "$env:LOCALAPPDATA\Android\Sdk\emulator\emulator.exe" -avd LekhaBook_Pixel
```

**Shared report links** (D24). "Share" on a party or account statement makes a public link whose address comes from `PublicSite:BaseUrl` on the API. There is no default: set it to the address where the web app is deployed, or no links can be made. To try them locally, start the API from a shell with:

```powershell
$env:PublicSite__BaseUrl = 'http://localhost:5121'
```

**iOS** is only part of the build on a Mac, or when you ask for it: `dotnet build src/RudhraLekha.App -f net11.0-ios -p:IncludeIos=true` (needs a paired Mac).

`RudhraLekha.Server.slnf` is a solution filter without the MAUI app, for machines or CI runners without the mobile workloads.

## License

Proprietary — All Rights Reserved. Copyright © 2026 Lekha Books (LekhaBook Nepal). See [LICENSE](LICENSE) for details.
