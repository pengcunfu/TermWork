# Stop running host instances before `make build` / `make run`.
#
# Match the assembly name EXACTLY (`Get-Process -Name $assemblyName`). Never
# widen this to a wildcard: other local tools can share a name prefix and
# would be killed on every build.
#
# The host process keeps its output directory open (bin/Debug or bin/Release), so
# the next `dotnet build` fails with MSB3027 / MSB3021 ("file is locked by
# another process") until the old instance is gone. Closing it up front makes
# both targets repeatable without a second run.
#
# With -Configuration only instances started from that configuration's output
# (bin\<Configuration>\) are closed: `make run` uses Debug and `make build`
# uses Release, so the two can coexist without killing each other's process or
# locking each other's bin directory. Without it every instance is stopped.
# Usage: .\scripts\stop-app.ps1 [-Configuration Debug]

param(
    [string]$Project = '',
    [string]$Configuration = ''
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if (-not $Project) {
    $Project = Join-Path $root 'SigxorWorkbench\SigxorWorkbench.csproj'
}

if (-not (Test-Path $Project)) {
    Write-Error "Project not found: $Project"
    exit 1
}

# Read the host name from the project so this script stays pure ASCII and
# keeps working under Windows PowerShell 5.1 (which reads .ps1 as ANSI).
[xml]$projectXml = [System.IO.File]::ReadAllText($Project, [System.Text.Encoding]::UTF8)
$assemblyName = $projectXml.Project.PropertyGroup.AssemblyName
if (-not $assemblyName) {
    Write-Error "AssemblyName not found in $Project"
    exit 1
}

$running = @(Get-Process -Name $assemblyName -ErrorAction SilentlyContinue |
    Where-Object { $_.Id -ne $PID })

if ($Configuration) {
    $marker = "\bin\$Configuration\"
    $matched = @()
    foreach ($proc in $running) {
        $exePath = ''
        try {
            $exePath = [string]$proc.Path
        }
        catch {
            # Path not readable (elevated process): cannot tell which build it
            # is, so leave it alone rather than risk killing the other config.
        }
        if (-not $exePath) {
            Write-Output "[skip] pid $($proc.Id) path unreadable"
            continue
        }
        if ($exePath.Replace('/', '\').IndexOf(
                $marker, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
            Write-Output "[skip] pid $($proc.Id) is not a $Configuration build"
            continue
        }
        $matched += $proc
    }
    $running = $matched
}

if ($running.Count -eq 0) {
    Write-Output "[ok] no running $assemblyName"
    exit 0
}

$failed = @()
foreach ($proc in $running) {
    $pidValue = $proc.Id

    # Never touch the self-updater helper: it is a short-lived child process
    # that owns the staged payload and restarts the app once the old process
    # exits, so killing it would leave an update half applied.
    $commandLine = ''
    try {
        $cim = Get-CimInstance Win32_Process -Filter "ProcessId = $pidValue" -ErrorAction Stop
        $commandLine = [string]$cim.CommandLine
    }
    catch {
        # Command line not readable (elevated process, WMI disabled): fall
        # through and treat it as a normal instance.
    }

    if ($commandLine -match '--updater') {
        Write-Output "[skip] pid $pidValue is the updater helper"
        continue
    }

    # Ask the window to close first so the app can save its settings, then
    # terminate whatever is left (a tray-only instance has no main window).
    try {
        $null = $proc.CloseMainWindow()
    }
    catch {
        # Already exiting, or the window cannot receive WM_CLOSE.
    }
    try {
        $null = $proc.WaitForExit(3000)
    }
    catch {
        # WaitForExit only fails when the handle is already gone.
    }

    if (-not $proc.HasExited) {
        Write-Output "[info] pid $pidValue ignored WM_CLOSE, terminating"
        try {
            $proc.Kill()
            $null = $proc.WaitForExit(5000)
        }
        catch {
            $failed += "pid $pidValue ($($_.Exception.Message))"
            continue
        }
    }

    if ($proc.HasExited) {
        Write-Output "[ok] stopped $assemblyName (pid $pidValue)"
    }
    else {
        $failed += "pid $pidValue"
    }
}

if ($failed.Count -gt 0) {
    Write-Error "Unable to stop $assemblyName ($($failed -join ', ')); close it manually and retry."
    exit 1
}

exit 0
