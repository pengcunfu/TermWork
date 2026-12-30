# Upgrade a production SigxorWorkbench install by running the NSIS setup silently:
#   backup old exe -> setup /S -> verify new exe -> start new version.
# The setup stops the running instance, installs to the recorded InstallLocation
# (or %LOCALAPPDATA%\Programs\SigxorWorkbench), and writes the uninstall registry keys.
# If the new exe fails to start, the old exe is restored and started again.
#
# Usage:
#   .\scripts\upgrade.ps1 -ReleaseDir publish\release
#   .\scripts\upgrade.ps1 -Setup publish\release\SigxorWorkbench-0.2.3-win-x64-setup.exe
#   .\scripts\upgrade.ps1 -ReleaseDir publish\release -DryRun
#
# If this script is started from a terminal hosted by SigxorWorkbench itself, the
# installer's taskkill /T would kill the script and the setup mid-upgrade.
# In that case the script relaunches itself as a detached worker (spawned by
# WmiPrvSE, outside SigxorWorkbench's process tree and ConPTY job object) and exits.
#
# Keep this script ASCII-only for Windows PowerShell 5.1.

param(
    [string]$Setup = '',

    [string]$ReleaseDir = '',

    [switch]$DryRun,

    [switch]$Detached,

    [string]$LogPath = ''
)

$ErrorActionPreference = 'Stop'
$script:LogPath = $LogPath
if ($script:LogPath) {
    $logDir = Split-Path -Parent $script:LogPath
    if ($logDir) {
        New-Item -ItemType Directory -Force -Path $logDir | Out-Null
    }
    Set-Content -LiteralPath $script:LogPath -Value '' -Encoding UTF8
}

function Add-LogLine([string]$Line) {
    if ($script:LogPath) {
        try {
            Add-Content -LiteralPath $script:LogPath -Value $Line -Encoding UTF8
        } catch {
            # Logging must never break the upgrade.
        }
    }
}

function Fail([string]$Message) {
    Write-Host "[error] $Message" -ForegroundColor Red
    Add-LogLine "[error] $Message"
    exit 1
}

function Step([string]$Message) {
    Write-Host "[upgrade] $Message"
    Add-LogLine "[upgrade] $Message"
}

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

# Read the exe name from the project instead of duplicating it here.
$project = Join-Path $root 'SigxorWorkbench\SigxorWorkbench.csproj'
[xml]$projectXml = [System.IO.File]::ReadAllText($project, [System.Text.Encoding]::UTF8)
$assemblyName = $projectXml.Project.PropertyGroup.AssemblyName
if (-not $assemblyName) {
    Fail "AssemblyName not found in $project"
}

if (-not $ReleaseDir) {
    $ReleaseDir = Join-Path $root 'publish\release'
}
$ReleaseDir = [System.IO.Path]::GetFullPath($ReleaseDir)

if (-not $Setup) {
    if (-not (Test-Path -LiteralPath $ReleaseDir -PathType Container)) {
        Fail "release directory not found: $ReleaseDir"
    }
    $candidates = @(Get-ChildItem -LiteralPath $ReleaseDir -Filter '*setup.exe' -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    if ($candidates.Count -eq 0) {
        Fail "setup exe not found in: $ReleaseDir"
    }
    $Setup = $candidates[0].FullName
}
$Setup = [System.IO.Path]::GetFullPath($Setup)
if (-not (Test-Path -LiteralPath $Setup -PathType Leaf)) {
    Fail "setup exe not found: $Setup"
}

# The published exe is kept next to the setup by package-release.ps1; use it to
# verify the installed copy and for rollback.
$appExe = Join-Path $ReleaseDir "app-publish\$assemblyName.exe"

function Get-InstallDir {
    $regPaths = @(
        'Software\Microsoft\Windows\CurrentVersion\Uninstall\SigxorWorkbench',
        'Software\Microsoft\Windows\CurrentVersion\Uninstall\SigxorTermWork',
        'Software\Microsoft\Windows\CurrentVersion\Uninstall\TermWork'
    )
    foreach ($regPath in $regPaths) {
        try {
            $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($regPath)
            if ($key) {
                $loc = $key.GetValue('InstallLocation')
                $key.Close()
                if ($loc) {
                    return [System.IO.Path]::GetFullPath([string]$loc)
                }
            }
        } catch {
            # Try the next registry key.
        }
    }
    return (Join-Path $env:LOCALAPPDATA 'Programs\SigxorWorkbench')
}

$installDir = Get-InstallDir
$targetExe = Join-Path $installDir "$assemblyName.exe"
$targetName = "$assemblyName.exe"
$bak = "$targetExe.bak"

Step "setup       : $Setup"
Step "install dir : $installDir"
Step "target exe  : $targetExe"

function Restore-Backup {
    if (-not (Test-Path -LiteralPath $bak -PathType Leaf)) {
        return $false
    }
    try {
        New-Item -ItemType Directory -Force -Path $installDir | Out-Null
        Copy-Item -LiteralPath $bak -Destination $targetExe -Force
        return $true
    } catch {
        return $false
    }
}

function Get-TargetProcesses {
    @(Get-CimInstance Win32_Process -Filter "Name='$targetName'" -ErrorAction SilentlyContinue |
        Where-Object {
            $_.ExecutablePath -and
            ([System.IO.Path]::GetFullPath($_.ExecutablePath) -ieq $targetExe)
        })
}

function Start-Target {
    # A silent install starts the app itself; wait briefly for that process
    # instead of launching a second instance.
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline) {
        $procs = @(Get-TargetProcesses)
        if ($procs.Count -gt 0) {
            Step "running: $targetExe (pid $($procs[0].ProcessId))"
            return $true
        }
        Start-Sleep -Milliseconds 500
    }
    Step "starting new version"
    $proc = Start-Process -FilePath $targetExe -WorkingDirectory $installDir -PassThru
    Start-Sleep -Seconds 3
    if ($proc.HasExited) {
        return $false
    }
    Step "running: $targetExe (pid $($proc.Id))"
    return $true
}

function Test-AncestorProcess([string]$Name) {
    $current = $PID
    for ($i = 0; $i -lt 64; $i++) {
        $p = Get-CimInstance Win32_Process -Filter "ProcessId=$current" -ErrorAction SilentlyContinue
        if (-not $p) {
            return $false
        }
        if ($p.Name -ieq $Name) {
            return $true
        }
        $parent = [int]$p.ParentProcessId
        if ($parent -le 0 -or $parent -eq $current) {
            return $false
        }
        $current = $parent
    }
    return $false
}

if ($DryRun) {
    Step "dry run: would backup $targetExe to $bak"
    Step "dry run: would run `"$Setup`" /S silently (setup starts $targetExe)"
    exit 0
}

# Running from a SigxorWorkbench terminal: the installer kills SigxorWorkbench's process tree
# (and its ConPTY job object), which would kill this script and the setup.
# Relaunch as a detached worker through WMI and exit so the upgrade survives.
if (-not $Detached -and (Test-AncestorProcess "$assemblyName.exe")) {
    $workerLog = Join-Path $ReleaseDir 'upgrade.log'
    $psExe = (Get-Process -Id $PID).Path
    $workerArgs = @(
        '-NoProfile',
        '-WindowStyle', 'Hidden',
        '-ExecutionPolicy', 'Bypass',
        '-File', "`"$PSCommandPath`"",
        '-ReleaseDir', "`"$ReleaseDir`"",
        '-Setup', "`"$Setup`"",
        '-Detached',
        '-LogPath', "`"$workerLog`""
    ) -join ' '
    $cmdLine = "`"$psExe`" $workerArgs"
    try {
        $result = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
            CommandLine = $cmdLine
            CurrentDirectory = $root
        }
    } catch {
        Fail "failed to launch detached upgrade worker: $($_.Exception.Message)"
    }
    if (-not $result -or $result.ReturnValue -ne 0) {
        $code = if ($result) { $result.ReturnValue } else { 'unknown' }
        Fail "failed to launch detached upgrade worker (Win32_Process.Create returned $code)"
    }
    Step "running inside $assemblyName; upgrade continues in background (pid $($result.ProcessId))"
    Step "log: $workerLog"
    Step "this terminal will close when the installer restarts $assemblyName"
    exit 0
}

# 1) Back up the current exe (rolling single copy).
if (Test-Path -LiteralPath $targetExe -PathType Leaf) {
    Copy-Item -LiteralPath $targetExe -Destination $bak -Force
    Step "backup: $bak"
}

# 2) Run the NSIS installer silently. It closes the running instance, replaces
#    the files and updates shortcuts / uninstall registry keys.
Step "running silent install: $Setup /S"
try {
    # Do NOT use Start-Process -Wait: it also waits for child processes, and the
    # setup starts the new SigxorWorkbench.exe, which never exits. Wait only for setup.
    $setupProc = Start-Process -FilePath $Setup -ArgumentList '/S' -PassThru
    $setupProc.WaitForExit()
    $setupExit = $setupProc.ExitCode
} catch {
    Fail "failed to start setup: $($_.Exception.Message)"
}
if ($setupExit -ne 0) {
    if (Restore-Backup) {
        Step "restored old exe after setup failure"
    }
    Fail "setup failed with exit code $setupExit"
}

# 3) Verify the installed exe exists and matches the published build.
$installDir = Get-InstallDir
$targetExe = Join-Path $installDir "$assemblyName.exe"
if (-not (Test-Path -LiteralPath $targetExe -PathType Leaf)) {
    if (Restore-Backup) {
        Step "restored old exe after missing target"
    }
    Fail "installed exe not found: $targetExe"
}
if (Test-Path -LiteralPath $appExe -PathType Leaf) {
    $expectedHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $appExe).Hash
    $actualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $targetExe).Hash
    if ($expectedHash -ne $actualHash) {
        if (Restore-Backup) {
            Step "restored old exe after hash mismatch"
        }
        Fail "installed exe does not match the published build: $targetExe"
    }
}
Step "installed: $targetExe"

# 4) Start the new version. On failure roll back to the backup and start it.
if (Start-Target) {
    Step "done"
    exit 0
}

Step "start failed, rolling back"
if (Restore-Backup) {
    $proc = Start-Process -FilePath $targetExe -WorkingDirectory $installDir -PassThru
    Start-Sleep -Seconds 3
    if (-not $proc.HasExited) {
        Step "rolled back to previous version (pid $($proc.Id))"
    } else {
        Fail "rollback start failed; backup is at $bak"
    }
} else {
    Fail "start failed and no backup exists: $targetExe"
}
exit 1
