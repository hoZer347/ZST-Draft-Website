# Promote the latest build (bin\Debug\net9.0) to the live copy (run\) the
# watchdog runs. Use this after changing server code + building - the watchdog
# runs run\ (not bin\Debug) so the VS Code C# Dev Kit's rebuilds can't kill the
# live server, but that also means code changes don't go live until you copy them
# here.
#
#   1. build the server (dotnet build, or let the IDE build)
#   2. .\deploy-run.ps1
#
# -Archive does the same for the ZST 4 archive (archive-site.ps1): build its
# server folder, then .\deploy-run.ps1 -Archive. The live server keeps running.
#
# Uses the pause flag so the watchdog stands down while run\ is unlocked + copied.
# When the stack runs in another session (the boot task's session 0) it is out of
# this shell's reach, so the deploy is handed to that task (start-server.ps1 runs
# this script there when .deploy-requested exists, passing -Archive when it says so).
# A stack in this shell's own session is stopped directly; a failure there is an error.
param([switch]$Archive)
$ErrorActionPreference = 'Stop'
$root    = $PSScriptRoot
. (Join-Path $root 'archive-site.ps1')
. (Join-Path $root 'stack-task.ps1')
$request = Join-Path $root '.deploy-requested'
$handoffTimeoutSec = 90
if ($Archive) {
    $serverDir = $archiveServer
    $process   = $archiveProcess
    $pause     = $archivePause
} else {
    $serverDir = $root
    $process   = 'DraftLeagueLive'
    $pause     = Join-Path $root '.server-paused'
}
$src    = Join-Path $serverDir 'bin\Debug\net9.0'
$dst    = Join-Path $serverDir 'run'
$nested = Join-Path $src 'run'

if (-not (Test-Path (Join-Path $src 'DraftLeague.Web.dll'))) {
    Write-Error "No build at $src - run 'dotnet build' first."; exit 1
}

$stackTask = Get-StackTaskName
$outOfReach = $stackTask -eq $StackBootTaskName -and (Get-Process -Id $PID).SessionId -ne $StackBootSessionId
$handoff = $false
New-Item -ItemType File -Path $pause -Force | Out-Null   # watchdog stands down
try {
    # The server runs as a renamed copy of its apphost (so the Dev Kit doesn't
    # kill it by name, see keep-server-up.ps1). Stop it to unlock run\.
    try {
        Get-Process -Name $process -ErrorAction SilentlyContinue | Stop-Process -Force
    } catch {
        if (-not $outOfReach) { throw "Can't stop $process in this session: $($_.Exception.Message)" }
        $handoff = $true
    }
    if (-not $handoff) {
        Start-Sleep -Seconds 2                             # let run\ file locks release
        robocopy $src $dst /MIR /XD $nested /NFL /NDL /NJH /NJS /nc /ns /np | Out-Null
        # /MIR mirrors bin\Debug, which has no renamed exe, re-create the renamed
        # apphost (a byte copy of the exe; it loads DraftLeague.Web.dll by the
        # DLL's embedded name, so the rename is purely the process name).
        Copy-Item (Join-Path $dst 'DraftLeague.Web.exe') (Join-Path $dst "$process.exe") -Force
        Write-Host "Promoted $src -> $dst ($process.exe)."
    }
}
finally {
    Remove-Item $pause -Force -ErrorAction SilentlyContinue  # watchdog relaunches run\
}

if ($handoff) {
    Set-Content -Path $request -Value $(if ($Archive) { 'archive' } else { 'live' }) -Encoding ascii
    try {
        $null = Start-StackTask $handoffTimeoutSec
    } catch {
        Remove-Item $request -Force -ErrorAction SilentlyContinue
        Write-Error "Can't stop the live server and can't start the $stackTask task: $($_.Exception.Message)"; exit 1
    }
    $deadline = (Get-Date).AddSeconds($handoffTimeoutSec)
    while ((Test-Path $request) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 1 }
    $built = (Get-Item (Join-Path $src 'DraftLeague.Web.dll')).LastWriteTime
    $live  = (Get-Item (Join-Path $dst 'DraftLeague.Web.dll')).LastWriteTime
    if ($built -ne $live) {
        Remove-Item $request -Force -ErrorAction SilentlyContinue
        Write-Error "The $stackTask task did not promote the build within ${handoffTimeoutSec}s."; exit 1
    }
    Write-Host "Promoted $src -> $dst through the $stackTask task."
}
Write-Host "Watchdog will relaunch $process from $dst within ~20s."
