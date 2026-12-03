# Production deployment on Windows IIS

For legacy IIS deployments, manually run the CI workflow on `main` with `publish_iis` selected. It builds and publishes the API and Web after the server tests pass. The Windows VM checks the `iis-production` GitHub release every five minutes. It verifies the ZIP against GitHub's SHA-256 digest, stages both apps, and updates these IIS sites together.

| IIS site | Public address |
|---|---|
| `LekhaBookNepalWebsite` | [lekhabooknepal.com](https://lekhabooknepal.com/) |
| `ApiLekhaBookNepal` | [api.lekhabooknepal.com](https://api.lekhabooknepal.com/) |

## One-time VM setup

1. Confirm both existing IIS sites are started with their hostname bindings. Give each site a dedicated 64-bit app pool with **No Managed Code** and **ApplicationPoolIdentity**. Install the [.NET 10 Hosting Bundle](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/hosting-bundle?view=aspnetcore-10.0) and IIS Management Scripts and Tools if they are absent. Also install the IIS **WebSocket Protocol** feature (`Install-WindowsFeature Web-WebSockets`, or Turn Windows features on or off → IIS → World Wide Web Services → Application Development Features → WebSocket Protocol) and keep Cloudflare **Network → WebSockets** on. Without them the Blazor circuit falls back to long polling, which adds a request round trip to every UI event.
2. Provision a PostgreSQL database and role for Rudhra Lekha. Keep its Npgsql connection string on the VM. For an existing database, apply the API's application and Identity migrations before the first rollout. For a new empty database, the installer can apply both sets of migrations during the first rollout.
3. Copy this directory to the VM. From an elevated 64-bit Windows PowerShell session in that directory, run the installer and enter the PostgreSQL connection string at the masked prompt.

   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-IisDeployment.ps1
   ```

   Add `-InitializeDatabase` for a new empty database if the application role can apply the initial schema. The task turns off startup migrations after the first successful rollout. Apply later production migrations separately before releasing API changes that require them.

The installer creates and starts the **LekhaBook IIS Deployment** scheduled task. The task uses the public release channel over outbound HTTPS. The VM needs access to GitHub's release API and downloads, both public Rudhra Lekha URLs, and the PostgreSQL instance.

For a VM with the original scheduled task, refresh its installed `Deploy-Iis.ps1` from this directory before publishing the first Rudhra Lekha package. The updated script expects the new API and web assembly names and checks for the new browser title.

## Verify a rollout

Open the [CI workflow](https://github.com/mbudhathoki23/LekhaBook/actions/workflows/ci.yml) and check **Package Web and API for IIS**. The package includes a `revision.txt` with its commit SHA. On the VM, check `%ProgramData%\LekhaBook-IIS\last-deployment.log` and the scheduled task's last run result.

The rollout requires the public API [readiness endpoint](https://api.lekhabooknepal.com/health/ready) to report `{"status":"ready"}` and the [web site](https://lekhabooknepal.com/) to return the Rudhra Lekha Blazor page. Both responses must include the package commit in `X-LekhaBook-Revision`. If a check fails, the task restores both previous IIS paths. A failed package waits for a newer package or an explicit retry. Correct the issue shown in the log before retrying.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:ProgramData\LekhaBook-IIS\Deploy-Iis.ps1" -Retry
```

The original IIS roots remain available. The deployment keeps the active and preceding release directories, with attachments and both apps' data-protection keys in the separate `data` directory. It stores the API connection string and any additional API production settings in the administrator-protected `api-settings.json` on the VM and copies those settings into each API release. Include the database and the `data` directory in production backups.
