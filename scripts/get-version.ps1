<#
.SYNOPSIS
    Prints the version of this checkout: MAJOR.MINOR from the VERSION file plus the number of commits.

.DESCRIPTION
    The commit count only goes up, so every build from a newer commit has a higher version and a higher
    Android versionCode, with no file to edit or commit. CI must check out the full history
    (fetch-depth: 0), or the count is too low.

.EXAMPLE
    ./scripts/get-version.ps1                 # 1.0.57
    ./scripts/get-version.ps1 -BuildNumber    # 57
#>
param([switch]$BuildNumber)

$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..'
$majorMinor = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
if ($majorMinor -notmatch '^\d+\.\d+$') { throw "VERSION must be MAJOR.MINOR, found '$majorMinor'." }

$count = git -C $root rev-list --count HEAD
if ($LASTEXITCODE -ne 0 -or $count -notmatch '^\d+$') { throw 'Could not count commits. Is this a git checkout with full history?' }
if ((git -C $root rev-parse --is-shallow-repository) -eq 'true') {
    throw 'Shallow checkout: the commit count would be wrong. Fetch the full history first.'
}

if ($BuildNumber) { $count } else { "$majorMinor.$count" }
