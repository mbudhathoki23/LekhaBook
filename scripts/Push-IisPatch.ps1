[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Api', 'Web')][string]$Component,
    [string]$PublishedDirectory
)

$ErrorActionPreference = 'Stop'
$repositoryName = if ($Component -eq 'Api') { 'DeployLekhaBookApi' } else { 'DeployLekhaBook' }
$repository = (Resolve-Path -LiteralPath "C:\Projects\Deploy\$repositoryName").Path
$patchPath = Join-Path $repository 'Patch'
$assembly = "RudhraLekha.$Component"

if ((git -C $repository remote get-url origin) -ne "https://github.com/VismaProjectDeploy/$repositoryName.git") {
    throw "The origin in $repository does not match the deployment repository."
}
if ((git -C $repository branch --show-current) -ne 'main') {
    throw "Publish requires the existing main checkout in $repository."
}
git -C $repository fetch origin main
if ($LASTEXITCODE -ne 0) { throw "Could not fetch $repositoryName." }
git -C $repository merge-base --is-ancestor origin/main HEAD
if ($LASTEXITCODE -ne 0) { throw "$repositoryName is behind or has diverged from origin/main." }

$source = if ($PublishedDirectory) { (Resolve-Path -LiteralPath $PublishedDirectory).Path } else { $patchPath }
foreach ($name in 'web.config', "$assembly.dll", "$assembly.runtimeconfig.json") {
    if (!(Test-Path -LiteralPath (Join-Path $source $name) -PathType Leaf)) { throw "Publish is missing $name." }
}
foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File -Force) {
    if ($file.Name -match '^appsettings\.Local\.json$|\.(pfx|p12|pem|key)$') {
        throw "The publish contains a local settings file or private key: $($file.Name)."
    }
    if ($file.Name -like 'appsettings*.json') {
        $settings = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        foreach ($value in $settings.ConnectionStrings.PSObject.Properties.Value) {
            if (![string]::IsNullOrWhiteSpace([string]$value)) { throw 'Published connection strings must be empty.' }
        }
    }
}

if ($source -ne $patchPath) {
    if (git -C $repository status --porcelain -- Patch) { throw 'The deployment Patch folder has local changes.' }
    if ((Get-Item -LiteralPath $patchPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The deployment Patch folder must be a normal local folder.'
    }
    robocopy.exe $source $patchPath /MIR /COPY:DAT /XJ /R:2 /W:2 /NFL /NDL /NJH /NJS /NP
    if ($LASTEXITCODE -ge 8) { throw "Publish copy failed with Robocopy code $LASTEXITCODE." }
}

git -C $repository add -A -- Patch
if ($LASTEXITCODE -ne 0) { throw 'Could not stage the published Patch folder.' }
git -C $repository diff --cached --quiet -- Patch
if ($LASTEXITCODE -eq 1) {
    git -C $repository commit --only -m "Publish Rudhra Lekha $Component patch" -- Patch
    if ($LASTEXITCODE -ne 0) { throw "Could not commit the $Component patch." }
} elseif ($LASTEXITCODE -ne 0) {
    throw 'Could not inspect the staged Patch folder.'
}

git -C $repository push origin HEAD:refs/heads/main
if ($LASTEXITCODE -ne 0) { throw "Could not push $repositoryName. The local commit can be retried." }
