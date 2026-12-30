# Check that VERSION / SigxorWorkbench.csproj / CHANGELOG.md agree.
# Usage: .\scripts\verify-version.ps1

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$versionPath = Join-Path $root 'VERSION'
$csprojPath = Join-Path $root 'SigxorWorkbench\SigxorWorkbench.csproj'
$changelogPath = Join-Path $root 'CHANGELOG.md'

$failures = @()

$version = (Get-Content $versionPath -Raw).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    $failures += "VERSION: '$version' is not semver"
}

[xml]$projectXml = [System.IO.File]::ReadAllText($csprojPath, [System.Text.Encoding]::UTF8)
$csprojVersion = $projectXml.Project.PropertyGroup.Version
if ($csprojVersion -ne $version) {
    $failures += "SigxorWorkbench.csproj Version ($csprojVersion) != VERSION ($version)"
}

$changelog = Get-Content $changelogPath -Raw -Encoding UTF8
if ($changelog -notmatch [regex]::Escape("## [$version]")) {
    $failures += "CHANGELOG.md has no '## [$version]' entry"
}

if ($failures.Count -gt 0) {
    foreach ($failure in $failures) {
        Write-Error $failure
    }
    exit 1
}

Write-Output "[ok] version $version is consistent (VERSION / csproj / CHANGELOG)"
exit 0
