# Run once as an administrator on the IIS VM.
[CmdletBinding()]
param(
    [switch]$InitializeDatabase,
    [switch]$RunnerManaged
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
    -not [Environment]::Is64BitProcess) {
    throw 'Run the installer in an elevated 64-bit Windows PowerShell session on the IIS VM.'
}

$root = Join-Path $env:ProgramData 'LekhaBook-IIS'
$taskName = 'LekhaBook IIS Deployment'
$settings = Join-Path $root 'api-settings.json'
$iisAdmin = Join-Path $env:windir 'System32/inetsrv/Microsoft.Web.Administration.dll'
if (-not (Test-Path -LiteralPath $iisAdmin)) {
    throw 'IIS Management Scripts and Tools must be installed on the VM.'
}
if ($InitializeDatabase -and (Test-Path -LiteralPath $settings)) {
    throw 'InitializeDatabase is only for the first installation against a new PostgreSQL database.'
}
& (Join-Path $PSScriptRoot 'Deploy-Iis.ps1') -CheckConfiguration

New-Item -ItemType Directory -Path $root -Force | Out-Null
if ((Get-Item -LiteralPath $root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'The deployment directory must be a local directory.'
}
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $rule = [Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier]::new($sid),
        'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
}
Set-Acl -LiteralPath $root -AclObject $acl

if (-not (Test-Path -LiteralPath $settings)) {
    $secret = Read-Host 'Production PostgreSQL connection string (Npgsql format)' -AsSecureString
    if ($secret.Length -eq 0) { throw 'A PostgreSQL connection string is required.' }
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
    try {
        @{
            ConnectionStrings = @{ LekhaBook = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
            PublicSite = @{ BaseUrl = 'https://lekhabooknepal.com' }
            Database = @{ MigrateOnStartup = $false }
        } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $settings -Encoding UTF8
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
        $secret.Dispose()
    }
}
if ($InitializeDatabase) {
    New-Item -ItemType File -Path (Join-Path $root 'initialize-database') | Out-Null
}

$agent = Join-Path $root 'Deploy-Iis.ps1'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Deploy-Iis.ps1') -Destination $agent -Force
$arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}"' -f $agent
if ($RunnerManaged) { $arguments += ' -FailOnRejectedRelease' }
$action = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument (
    $arguments
)
$taskSettings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 20)
$task = @{
    TaskName = $taskName
    Action = $action
    Settings = $taskSettings
    User = 'SYSTEM'
    RunLevel = 'Highest'
}
if (-not $RunnerManaged) {
    $task.Trigger = New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 5)
}
Register-ScheduledTask @task -Force | Out-Null
if ($RunnerManaged) {
    Write-Host "Registered $taskName for the GitHub Actions runner to start. Deployment logs are under $root."
} else {
    Start-ScheduledTask -TaskName $taskName
    Write-Host "Started $taskName. Deployment logs are under $root."
}
