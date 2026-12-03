<#
.SYNOPSIS
    Builds the offline-first Rudhra Lekha Android APK. Use -IncludeWindows for the Windows app
    or -IncludeServer to publish the API and Web projects with the signed APK download.

    Version and build number default to ./scripts/get-version.ps1 (VERSION file plus the commit count).

.EXAMPLE
    ./scripts/publish-release.ps1
    ./scripts/publish-release.ps1 -Version "1.1.0" -BuildNumber 120
#>
param(
    [string]$Version,
    [int]$BuildNumber,
    [switch]$SkipAndroid,
    [switch]$IncludeWindows,
    [switch]$IncludeServer
)

$ErrorActionPreference = 'Stop'

if (-not $BuildNumber) { $BuildNumber = [int](& "$PSScriptRoot/get-version.ps1" -BuildNumber) }
if (-not $Version) { $Version = & "$PSScriptRoot/get-version.ps1" }

$outDir = Join-Path $PSScriptRoot "..\artifacts\release-$Version"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$webPublishProperties = @()
if (-not $SkipAndroid) {
    Write-Host "Publishing the Android APK" -ForegroundColor Cyan
    dotnet publish src/RudhraLekha.App/RudhraLekha.App.csproj -f net10.0-android -c Release `
        -p:ApplicationDisplayVersion="$Version" -p:RudhraBuildNumber="$BuildNumber" `
        -p:ApplicationVersion="$BuildNumber" `
        -o "$outDir\android"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $signedApk = (Resolve-Path -LiteralPath "$outDir\android\RudhraLekha-Signed.apk").Path
    $webPublishProperties += "-p:RudhraLekhaSignedApk=$signedApk"
    $webPublishProperties += "-p:RudhraLekhaSignedApkVersion=$Version"
}

if ($IncludeServer) {
    Write-Host "Publishing RudhraLekha.Api -> $outDir\api" -ForegroundColor Cyan
    dotnet publish src/RudhraLekha.Api/RudhraLekha.Api.csproj -c Release -p:RudhraBuildNumber="$BuildNumber" -o "$outDir\api"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host "Publishing RudhraLekha.Web -> $outDir\web" -ForegroundColor Cyan
    dotnet publish src/RudhraLekha.Web/RudhraLekha.Web.csproj -c Release -p:RudhraBuildNumber="$BuildNumber" -o "$outDir\web" @webPublishProperties
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ($IncludeWindows) {
    Write-Host "Publishing the Windows app" -ForegroundColor Cyan
    dotnet publish src/RudhraLekha.App/RudhraLekha.App.csproj -f net10.0-windows10.0.19041.0 -c Release `
        -p:ApplicationDisplayVersion="$Version" -p:RudhraBuildNumber="$BuildNumber" `
        -p:ApplicationVersion="$BuildNumber" `
        -o "$outDir\windows"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "`nRelease build finished! Artifacts are in: $outDir" -ForegroundColor Green
