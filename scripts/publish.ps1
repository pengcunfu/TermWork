# Framework-dependent single-file publish (does not bundle the .NET runtime;
# the target machine needs the .NET 10 Desktop Runtime + WebView2 Runtime).
# Usage: .\scripts\publish.ps1
#        .\scripts\publish.ps1 -Zip

param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Runtime = 'win-x64',

    [string]$OutputDir = '',

    [switch]$Zip,

    [switch]$NoSingleFile
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'SigxorWorkbench\SigxorWorkbench.csproj'
$versionPath = Join-Path $root 'VERSION'

if (-not (Test-Path $project)) {
    Write-Error "Project not found: $project"
    exit 1
}

[xml]$projectXml = [System.IO.File]::ReadAllText($project, [System.Text.Encoding]::UTF8)
$assemblyName = $projectXml.Project.PropertyGroup.AssemblyName
if (-not $assemblyName) {
    Write-Error "AssemblyName not found in $project"
    exit 1
}

if (-not $OutputDir) {
    $OutputDir = Join-Path $root "publish\$Runtime"
}

$semver = '0.0.0'
if (Test-Path $versionPath) {
    $semver = (Get-Content $versionPath -Raw).Trim()
}

if (Test-Path $OutputDir) {
    try {
        Remove-Item -Path $OutputDir -Recurse -Force -ErrorAction Stop
    } catch {
        Write-Error @"
Unable to clean output directory (files may be in use): $OutputDir
Close any running $assemblyName.exe, then retry.
$($_.Exception.Message)
"@
        exit 1
    }
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    # --no-self-contained (NOT "--self-contained false"): PublishSingleFile=true
    # makes the SDK infer SelfContained=true, which bundles ~255MB of runtime.
    '--no-self-contained',
    '-o', $OutputDir,
    "-p:Version=$semver",
    "-p:InformationalVersion=$semver"
)

if (-not $NoSingleFile) {
    $publishArgs += @(
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true'
    )
}

Write-Host "[publish] dotnet $($publishArgs -join ' ')"
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    Write-Error 'dotnet publish failed'
    exit 1
}

# Strip pdb / xml: the single-file bundle does not need them next to the exe.
Get-ChildItem -Path $OutputDir -Include '*.pdb', '*.xml' -Recurse |
    Remove-Item -Force -ErrorAction SilentlyContinue

$exe = Join-Path $OutputDir "$assemblyName.exe"
if (-not (Test-Path $exe)) {
    Write-Error "Publish output missing: $exe"
    exit 1
}

Write-Host ('[publish] {0} ({1:N1} MB)' -f $exe, ((Get-Item $exe).Length / 1MB))

if ($Zip) {
    $zipPath = Join-Path $root "$assemblyName-$semver-$Runtime.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $OutputDir '*') -DestinationPath $zipPath -Force
    Write-Host ('[publish] {0} ({1:N1} MB)' -f $zipPath, ((Get-Item $zipPath).Length / 1MB))
}

exit 0
