# Bump SigxorWorkbench version and keep VERSION / SigxorWorkbench.csproj in sync.
# CHANGELOG.md is intentionally NOT touched here; the release notes are
# written manually (or by the AI assistant) before committing.
# Usage:
#   .\scripts\bump-version.ps1                  # bump patch (0.2.0 -> 0.2.1)
#   .\scripts\bump-version.ps1 -Part minor      # bump minor
#   .\scripts\bump-version.ps1 -Part major      # bump major
#   .\scripts\bump-version.ps1 -DryRun          # print the new version only
#   .\scripts\bump-version.ps1 -Root <dir>      # operate on another checkout

param(
    [ValidateSet('patch', 'minor', 'major')]
    [string]$Part = 'patch',

    [string]$Root = '',

    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Root)) {
    $root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
} else {
    $root = (Resolve-Path $Root).Path
}

$versionPath = Join-Path $root 'VERSION'
$csprojPath = Join-Path $root 'SigxorWorkbench\SigxorWorkbench.csproj'

$current = ([System.IO.File]::ReadAllText($versionPath, [System.Text.Encoding]::UTF8)).Trim()
if ($current -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
    Write-Error "VERSION '$current' is not semver"
    exit 1
}

$major = [int]$Matches[1]
$minor = [int]$Matches[2]
$patch = [int]$Matches[3]

switch ($Part) {
    'major' { $major++; $minor = 0; $patch = 0 }
    'minor' { $minor++; $patch = 0 }
    default { $patch++ }
}

$new = "$major.$minor.$patch"
$asm = "$major.$minor.$patch.0"

if ($DryRun) {
    Write-Output "[dry-run] version would change: $current -> $new"
    exit 0
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# 1) VERSION
[System.IO.File]::WriteAllText($versionPath, "$new`n", $utf8NoBom)

# 2) SigxorWorkbench.csproj
$csproj = [System.IO.File]::ReadAllText($csprojPath, [System.Text.Encoding]::UTF8)
$csproj = $csproj -replace '<Version>[^<]*</Version>', "<Version>$new</Version>"
$csproj = $csproj -replace '<AssemblyVersion>[^<]*</AssemblyVersion>', "<AssemblyVersion>$asm</AssemblyVersion>"
$csproj = $csproj -replace '<FileVersion>[^<]*</FileVersion>', "<FileVersion>$asm</FileVersion>"
$csproj = $csproj -replace '<InformationalVersion>[^<]*</InformationalVersion>', "<InformationalVersion>$new</InformationalVersion>"
[System.IO.File]::WriteAllText($csprojPath, $csproj, $utf8NoBom)

if ([string]::IsNullOrWhiteSpace($Root)) {
    $check = ([System.IO.File]::ReadAllText($csprojPath, [System.Text.Encoding]::UTF8))
    if ($check -notmatch [regex]::Escape("<Version>$new</Version>")) {
        Write-Error "SigxorWorkbench.csproj was not updated to $new"
        exit 1
    }
}

Write-Output "[ok] version bumped: $current -> $new"
Write-Output "[hint] write the CHANGELOG.md entry for [$new] before committing"
exit 0
