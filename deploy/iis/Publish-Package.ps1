[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Revision,
    [int]$BuildNumber
)

$ErrorActionPreference = 'Stop'

# The version comes from the VERSION file and the commit count (scripts/get-version.ps1, needs full history).
if (-not $BuildNumber) { $BuildNumber = [int](& "$PSScriptRoot/../../scripts/get-version.ps1" -BuildNumber) }
$version = "$((Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../VERSION') -Raw).Trim()).$BuildNumber"
$repo = Join-Path $PSScriptRoot '../..'
$temp = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName
$staging = Join-Path $temp "lekhabook-iis-$([guid]::NewGuid())"
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    foreach ($component in @{ api = 'RudhraLekha.Api'; web = 'RudhraLekha.Web' }.GetEnumerator()) {
        $project = Join-Path $repo "src/$($component.Value)/$($component.Value).csproj"
        $publish = Join-Path $staging $component.Key
        dotnet publish $project -c Release -p:UseAppHost=false -p:RudhraBuildNumber=$BuildNumber -o $publish
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($component.Value)." }
        foreach ($file in @('web.config', "$($component.Value).dll")) {
            if (-not (Test-Path -LiteralPath (Join-Path $publish $file) -PathType Leaf)) {
                throw "Publish for $($component.Value) is missing $file."
            }
        }
    }

    Set-Content -LiteralPath (Join-Path $staging 'revision.txt') -Value $Revision -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $staging 'version.txt') -Value $version -Encoding Ascii
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    Compress-Archive -Path (Join-Path $staging '*') `
        -DestinationPath (Join-Path $OutputDirectory 'lekhabook-iis.zip') -Force
} finally {
    $staged = Get-Item -LiteralPath $staging
    if ($staged.Parent.FullName -eq $temp -and -not ($staged.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $staged.FullName -Recurse -Force
    }
}
