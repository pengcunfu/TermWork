# Build the release artifacts: portable zip + NSIS installer + sha256 files.
# Usage:
#   .\scripts\package-release.ps1
#   .\scripts\package-release.ps1 -OutputDir .\publish\release -NsisDir D:\App\Package\NSIS3.11
# Output layout (default OutputDir = publish\release):
#   SigxorWorkbench-<ver>-win-x64.zip
#   SigxorWorkbench-<ver>-win-x64.zip.sha256
#   SigxorWorkbench-<ver>-win-x64.exe            (standalone exe used by self-update)
#   SigxorWorkbench-<ver>-win-x64.exe.sha256
#   SigxorWorkbench-<ver>-win-x64-setup.exe
#   SigxorWorkbench-<ver>-win-x64-setup.exe.sha256

param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Runtime = 'win-x64',

    [string]$OutputDir = '',

    [string]$NsisDir = '',

    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'SigxorWorkbench\SigxorWorkbench.csproj'
$versionPath = Join-Path $root 'VERSION'

if (-not (Test-Path $versionPath)) {
    Write-Error "VERSION file missing: $versionPath"
    exit 1
}
$semver = (Get-Content $versionPath -Raw).Trim()

# Keep this script ASCII-only for Windows PowerShell 5.1; read the exe name
# from the project instead of duplicating the assembly name here.
[xml]$projectXml = [System.IO.File]::ReadAllText($project, [System.Text.Encoding]::UTF8)
$assemblyName = $projectXml.Project.PropertyGroup.AssemblyName
if (-not $assemblyName) {
    Write-Error "AssemblyName not found in $project"
    exit 1
}

if (-not $OutputDir) {
    $OutputDir = Join-Path $root 'publish\release'
}
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
if (Test-Path $OutputDir) {
    Remove-Item -Path $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

function Resolve-Makensis([string]$PreferredDir) {
    $dirs = @()
    if ($PreferredDir) { $dirs += $PreferredDir }
    if ($env:NSIS_DIR) { $dirs += $env:NSIS_DIR }
    $dirs += @(
        'D:\App\Package\NSIS3.11',
        (Join-Path ${env:ProgramFiles(x86)} 'NSIS'),
        (Join-Path $env:ProgramFiles 'NSIS')
    )

    foreach ($dir in $dirs) {
        if (-not $dir) { continue }
        foreach ($candidate in @(
            (Join-Path $dir 'makensis.exe'),
            (Join-Path $dir 'Bin\makensis.exe')
        )) {
            if (Test-Path $candidate) { return $candidate }
        }
    }

    $cmd = Get-Command makensis -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

$appPublish = Join-Path $OutputDir 'app-publish'

Write-Host "== 1/3 publish single-file app =="
& (Join-Path $PSScriptRoot 'publish.ps1') -Configuration $Configuration -Runtime $Runtime -OutputDir $appPublish
if ($LASTEXITCODE -ne 0) { throw "publish.ps1 failed" }

Write-Host "== 2/3 portable zip =="
$appStage = Join-Path $OutputDir "app\$assemblyName-$semver-$Runtime"
New-Item -ItemType Directory -Force -Path $appStage | Out-Null
Copy-Item -LiteralPath (Join-Path $appPublish "$assemblyName.exe") -Destination $appStage -Force
foreach ($extra in @('NOTICE', 'LICENSE')) {
    $source = Join-Path $appPublish $extra
    if (Test-Path $source) {
        Copy-Item -LiteralPath $source -Destination $appStage -Force
    }
}

$appZip = Join-Path $OutputDir "$assemblyName-$semver-$Runtime.zip"
# Compress-Archive writes entry names in the system ANSI codepage; use ZipArchive
# so entry names stay UTF-8 regardless of the system locale.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $appZip) { Remove-Item -LiteralPath $appZip -Force }
$zipStream = [System.IO.File]::Create($appZip)
$zip = New-Object System.IO.Compression.ZipArchive($zipStream, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $appStage -File) {
        $entry = $zip.CreateEntry($file.Name, [System.IO.Compression.CompressionLevel]::Optimal)
        $entryStream = $entry.Open()
        try {
            $fileStream = [System.IO.File]::OpenRead($file.FullName)
            try { $fileStream.CopyTo($entryStream) } finally { $fileStream.Dispose() }
        } finally { $entryStream.Dispose() }
    }
} finally {
    $zip.Dispose()
    $zipStream.Dispose()
}
$appHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $appZip).Hash.ToLower()
"$appHash  $(Split-Path -Leaf $appZip)" | Set-Content -LiteralPath "$appZip.sha256" -Encoding ASCII

Write-Host "== standalone exe (self-update asset) =="
$appExe = Join-Path $OutputDir "$assemblyName-$semver-$Runtime.exe"
Copy-Item -LiteralPath (Join-Path $appPublish "$assemblyName.exe") -Destination $appExe -Force
$exeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $appExe).Hash.ToLower()
"$exeHash  $(Split-Path -Leaf $appExe)" | Set-Content -LiteralPath "$appExe.sha256" -Encoding ASCII

if (-not $SkipInstaller) {
    Write-Host "== 3/3 NSIS installer =="
    $makensis = Resolve-Makensis $NsisDir
    if (-not $makensis) {
        throw "makensis.exe not found. Install NSIS 3.x, pass -NsisDir, or use -SkipInstaller."
    }

    # Stage into ASCII names so makensis never has to parse a repository path
    # with spaces or non-ASCII characters on its command line.
    $installerStage = Join-Path $OutputDir 'installer-stage'
    if (Test-Path $installerStage) {
        Remove-Item -Path $installerStage -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $installerStage | Out-Null

    Copy-Item -LiteralPath (Join-Path $appStage "$assemblyName.exe") `
        -Destination (Join-Path $installerStage 'app.exe') -Force
    Copy-Item -LiteralPath (Join-Path $appPublish 'NOTICE') `
        -Destination (Join-Path $installerStage 'NOTICE') -Force
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') `
        -Destination (Join-Path $installerStage 'LICENSE') -Force
    Copy-Item -LiteralPath (Join-Path $root 'SigxorWorkbench\Resources\icon.ico') `
        -Destination (Join-Path $installerStage 'icon.ico') -Force

    $installerOutput = Join-Path $installerStage 'installer-output.exe'
    $nsi = Join-Path $PSScriptRoot 'installer.nsi'
    $makensisArgs = @(
        '/V2',
        "/DAPP_VERSION=$semver",
        "/DSOURCE_EXE=$(Join-Path $installerStage 'app.exe')",
        "/DNOTICE_FILE=$(Join-Path $installerStage 'NOTICE')",
        "/DLICENSE_FILE=$(Join-Path $installerStage 'LICENSE')",
        "/DICON_FILE=$(Join-Path $installerStage 'icon.ico')",
        "/DOUTFILE=$installerOutput",
        $nsi
    )
    & $makensis @makensisArgs
    if ($LASTEXITCODE -ne 0) { throw "makensis failed" }

    $setupExe = Join-Path $OutputDir "$assemblyName-$semver-$Runtime-setup.exe"
    Copy-Item -LiteralPath $installerOutput -Destination $setupExe -Force
    $setupHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $setupExe).Hash.ToLower()
    "$setupHash  $(Split-Path -Leaf $setupExe)" |
        Set-Content -LiteralPath "$setupExe.sha256" -Encoding ASCII

    Remove-Item -Path $installerStage -Recurse -Force
}

Write-Host ""
Write-Host "OK: release -> $OutputDir"
Get-ChildItem -Path $OutputDir -File |
    Select-Object Name, @{N = 'SizeMB'; E = { [math]::Round($_.Length / 1MB, 2) } } |
    Format-Table -AutoSize
