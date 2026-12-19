[CmdletBinding()]
param(
    [switch]$Retry,
    [switch]$CheckConfiguration,
    [switch]$FailOnRejectedRelease
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$releases = Join-Path $root 'releases'
$currentFile = Join-Path $root 'current.txt'
$failedFile = Join-Path $root 'failed.txt'
$pendingFile = Join-Path $root 'pending.json'
$initializeFile = Join-Path $root 'initialize-database'
$log = Join-Path $root 'last-deployment.log'
$sites = [ordered]@{
    ApiLekhaBookNepal = @{ Component = 'api'; HostName = 'api.lekhabooknepal.com' }
    LekhaBookNepalWebsite = @{ Component = 'web'; HostName = 'lekhabooknepal.com' }
}

function Write-DeploymentLog([string]$Message) {
    Add-Content -LiteralPath $log -Value "[$(Get-Date -Format o)] $Message"
    Write-Host $Message
}

function Save-State([string]$Path, [string]$Value) {
    $temporary = "$Path.tmp"
    [IO.File]::WriteAllText($temporary, $Value)
    if ([IO.File]::Exists($Path)) {
        [IO.File]::Replace($temporary, $Path, [NullString]::Value)
    } else {
        [IO.File]::Move($temporary, $Path)
    }
}

function Read-State([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        Get-Content -LiteralPath $Path -Raw
    }
}

function Get-SiteConfiguration {
    $manager = [Microsoft.Web.Administration.ServerManager]::new()
    try {
        foreach ($siteName in $sites.Keys) {
            $site = $manager.Sites[$siteName]
            if ($null -eq $site -or $site.State -ne 'Started' -or
                $sites[$siteName].HostName -notin $site.Bindings.Host) {
                throw "Expected a started IIS site named $siteName with its RudhraLekha hostname binding."
            }
            $app = $site.Applications['/']
            $poolName = $app.ApplicationPoolName
            $pool = $manager.ApplicationPools[$poolName]
            $appsUsingPool = @(
                foreach ($otherSite in $manager.Sites) {
                    $otherSite.Applications | Where-Object { $_.ApplicationPoolName -eq $poolName }
                }
            )
            if ($null -eq $pool -or $appsUsingPool.Count -ne 1 -or
                $pool.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity' -or $pool.Enable32BitAppOnWin64) {
                throw "$siteName needs a dedicated 64-bit IIS pool using ApplicationPoolIdentity."
            }
            [pscustomobject]@{
                Name = $siteName
                Pool = $poolName
                Path = $app.VirtualDirectories['/'].PhysicalPath
            }
        }
    } finally {
        $manager.Dispose()
    }
}

function Set-SitePaths($Configuration) {
    $running = @(Get-SiteConfiguration)
    foreach ($target in $Configuration) {
        if ($target.Pool -ne ($running | Where-Object Name -eq $target.Name).Pool) {
            throw "The IIS pool for $($target.Name) changed during deployment."
        }
    }
    $manager = [Microsoft.Web.Administration.ServerManager]::new()
    try {
        foreach ($target in $Configuration) {
            $manager.Sites[$target.Name].Applications['/'].VirtualDirectories['/'].PhysicalPath = $target.Path
        }
        $manager.CommitChanges()
    } finally {
        $manager.Dispose()
    }

    $manager = [Microsoft.Web.Administration.ServerManager]::new()
    try {
        foreach ($target in $Configuration) {
            $pool = $manager.ApplicationPools[$target.Pool]
            if ($pool.State -eq 'Stopped') {
                $null = $pool.Start()
            } else {
                $null = $pool.Recycle()
            }
        }
    } finally {
        $manager.Dispose()
    }
}

function Remove-ReleaseFolder([string]$Path) {
    $directory = Get-Item -LiteralPath $Path
    $releaseDirectory = (Get-Item -LiteralPath $releases).FullName
    if ($directory.Name -match '^[a-f0-9]{32}$' -and $directory.Parent.FullName -eq $releaseDirectory -and
        -not ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $directory.FullName -Force -Recurse
    }
}

function Grant-PoolAccess([string]$Path, [string]$Pool, [Security.AccessControl.FileSystemRights]$Rights) {
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    $acl = Get-Acl -LiteralPath $Path
    $rule = [Security.AccessControl.FileSystemAccessRule]::new(
        "IIS AppPool\$Pool", $Rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.SetAccessRule($rule)
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Set-RevisionHeader([string]$Path, [string]$Revision) {
    $config = [xml](Get-Content -LiteralPath $Path -Raw)
    $server = $config.SelectSingleNode('/configuration/location/system.webServer')
    if ($null -eq $server) { throw 'The package web.config has no IIS system.webServer section.' }
    $protocol = $server.AppendChild($config.CreateElement('httpProtocol'))
    $headers = $protocol.AppendChild($config.CreateElement('customHeaders'))
    $header = $headers.AppendChild($config.CreateElement('add'))
    $header.SetAttribute('name', 'X-LekhaBook-Revision')
    $header.SetAttribute('value', $Revision)
    $config.Save($Path)
}

function Wait-ForSites([string]$Revision) {
    $deadline = (Get-Date).AddMinutes(2)
    do {
        try {
            $nonce = [guid]::NewGuid().ToString('N')
            $probe = @{ UseBasicParsing = $true; TimeoutSec = 10; MaximumRedirection = 0 }
            $api = Invoke-WebRequest "https://api.lekhabooknepal.com/health/ready?deploy=$nonce" @probe
            $web = Invoke-WebRequest "https://lekhabooknepal.com/?deploy=$nonce" @probe
            if ($api.StatusCode -eq 200 -and ($api.Content | ConvertFrom-Json).status -eq 'ready' -and
                $web.StatusCode -eq 200 -and $web.Headers['X-LekhaBook-Revision'] -eq $Revision -and
                $api.Headers['X-LekhaBook-Revision'] -eq $Revision -and
                $web.Content -match '<title>Rudhra Lekha</title>' -and $web.Content -match '_framework/blazor\.web') {
                return
            }
            $problem = 'The API readiness JSON, RudhraLekha Blazor page, or revision header did not match.'
        } catch {
            $problem = $_.Exception.Message
        }
        Start-Sleep -Seconds 5
    } while ((Get-Date) -lt $deadline)
    throw "Production smoke checks failed. $problem"
}

if ($CheckConfiguration) {
    Add-Type -Path (Join-Path $env:windir 'System32/inetsrv/Microsoft.Web.Administration.dll')
    $module = Join-Path $env:ProgramFiles 'IIS/ASP.NET Core Module/V2/aspnetcorev2.dll'
    $runtimes = Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.AspNetCore.App'
    if (-not (Test-Path -LiteralPath $module) -or
        -not (Get-ChildItem -LiteralPath $runtimes -Directory -ErrorAction SilentlyContinue | Where-Object Name -Like '11.0.*')) {
        throw 'Install the 64-bit .NET 11 Hosting Bundle with IIS support, then rerun the installer.'
    }
    Get-SiteConfiguration | Format-Table Name, Pool, Path
    return
}

function Restore-PendingDeployment {
    $pending = Read-State $pendingFile | ConvertFrom-Json
    if ((Read-State $currentFile) -ne $pending.Digest) {
        Write-DeploymentLog "Restoring both previous IIS paths after an unsuccessful rollout of $($pending.Revision)."
        Set-SitePaths $pending.Previous
        Save-State $failedFile $pending.Digest
    }
    Remove-Item -LiteralPath $pendingFile
}

# Serialize the scheduled task and explicitly requested retries.
$mutex = [Threading.Mutex]::new($false, 'Global\LekhaBook-IIS-Deployment')
$locked = $false
$download = $null
$releasePath = $null
$keepRelease = $false
try {
    try {
        $locked = $mutex.WaitOne(0)
    } catch [Threading.AbandonedMutexException] {
        $locked = $true
    }
    if (-not $locked) { return }

    Add-Type -Path (Join-Path $env:windir 'System32/inetsrv/Microsoft.Web.Administration.dll')
    if (Test-Path -LiteralPath $pendingFile) { Restore-PendingDeployment }

    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    try {
        $release = Invoke-RestMethod 'https://api.github.com/repos/mbudhathoki23/LekhaBook/releases/tags/iis-production' -TimeoutSec 20
    } catch {
        if ($_.Exception.Response.StatusCode -eq 'NotFound') {
            Write-Host 'Waiting for the first IIS release from GitHub Actions.'
            return
        }
        throw
    }
    $asset = $release.assets | Where-Object { $_.name -eq 'lekhabook-iis.zip' -and $_.state -eq 'uploaded' }
    if ($null -eq $asset) { return }
    if ($asset.digest -notmatch '^sha256:([a-f0-9]{64})$' -or
        $asset.browser_download_url -ne 'https://github.com/mbudhathoki23/LekhaBook/releases/download/iis-production/lekhabook-iis.zip') {
        throw 'GitHub did not return the expected IIS package URL and SHA-256 digest.'
    }
    $digest = $Matches[1].ToLowerInvariant()
    $current = Read-State $currentFile
    if ($current -eq $digest) { return }
    if (-not $Retry -and (Read-State $failedFile) -eq $digest) {
        if ($FailOnRejectedRelease) { throw 'The published IIS package was rejected. Review the VM deployment log before retrying.' }
        return
    }

    Set-Content -LiteralPath $log -Value ''
    $previous = @(Get-SiteConfiguration)
    $download = Join-Path $root 'package.zip'
    Invoke-WebRequest $asset.browser_download_url -UseBasicParsing -TimeoutSec 120 -OutFile $download
    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $digest) {
        throw 'IIS package checksum changed during download. The next poll will retry.'
    }
    $releasePath = Join-Path $releases ([guid]::NewGuid().ToString('N'))
    Expand-Archive -LiteralPath $download -DestinationPath $releasePath
    $revision = (Read-State (Join-Path $releasePath 'revision.txt')).Trim()
    if ($revision -notmatch '^[a-f0-9]{40}$') { throw 'The IIS package does not identify its commit.' }
    Write-DeploymentLog "Preparing commit $revision."

    $apiSettings = Read-State (Join-Path $root 'api-settings.json') | ConvertFrom-Json
    $version = if (Test-Path -LiteralPath (Join-Path $releasePath 'version.txt')) { (Read-State (Join-Path $releasePath 'version.txt')).Trim() } else { 'unknown' }
    # Every rollout updates the database (decision D41): the API applies pending migrations when it starts,
    # before it reports ready, so a failed migration fails the rollout and both IIS paths are restored.
    $apiSettings.Database.MigrateOnStartup = $true
    $targets = @(foreach ($site in $previous) {
        $component = $sites[$site.Name].Component
        $appPath = Join-Path $releasePath $component
        $entryPoint = if ($component -eq 'api') { 'RudhraLekha.Api.dll' } else { 'RudhraLekha.Web.dll' }
        foreach ($required in @('web.config', $entryPoint)) {
            if (-not (Test-Path -LiteralPath (Join-Path $appPath $required) -PathType Leaf)) {
                throw "The published $component is missing $required."
            }
        }
        Set-RevisionHeader (Join-Path $appPath 'web.config') $revision
        $keys = Join-Path $root "data/$component-keys"
        Grant-PoolAccess $keys $site.Pool Modify
        if ($component -eq 'api') {
            $attachments = Join-Path $root 'data/api-files'
            Grant-PoolAccess $attachments $site.Pool Modify
            $apiSettings | Add-Member -NotePropertyName DataProtection -NotePropertyValue @{ KeysPath = $keys } -Force
            $apiSettings | Add-Member -NotePropertyName Storage -NotePropertyValue @{ RootPath = $attachments } -Force
            $production = $apiSettings
        } else {
            $production = @{
                Api = @{ Embedded = $false; BaseUrl = 'https://api.lekhabooknepal.com/' }
                DataProtection = @{ KeysPath = $keys }
            }
        }
        $production | ConvertTo-Json -Depth 30 |
            Set-Content -LiteralPath (Join-Path $appPath 'appsettings.Production.json') -Encoding UTF8
        Grant-PoolAccess $appPath $site.Pool ReadAndExecute
        [pscustomobject]@{ Name = $site.Name; Pool = $site.Pool; Path = $appPath }
    })

    Save-State $pendingFile (@{ Previous = $previous; Digest = $digest; Revision = $revision } | ConvertTo-Json -Depth 6)
    $keepRelease = $true
    try {
        Set-SitePaths $targets
        Wait-ForSites $revision
        Save-State $currentFile $digest
    } catch {
        Restore-PendingDeployment
        throw
    }
    Remove-Item -LiteralPath $pendingFile
    if (Test-Path -LiteralPath $initializeFile) { Remove-Item -LiteralPath $initializeFile }
    Write-DeploymentLog "Deployed version $version ($revision). The database is up to date, the API is ready and the RudhraLekha web page responded."

    # Retain the active release and the previous IIS roots. The original site folders are outside this tree.
    $keep = @($releasePath) + @($previous | ForEach-Object { Split-Path -Parent $_.Path })
    Get-ChildItem -LiteralPath $releases -Directory | Where-Object FullName -NotIn $keep | ForEach-Object {
        Remove-ReleaseFolder $_.FullName
    }
} catch {
    Write-DeploymentLog $_.Exception.Message
    throw
} finally {
    try {
        if ($download -and (Test-Path -LiteralPath $download)) { Remove-Item -LiteralPath $download -Force }
        if ($releasePath -and -not $keepRelease -and (Test-Path -LiteralPath $releasePath)) {
            Remove-ReleaseFolder $releasePath
        }
    } finally {
        if ($locked) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
