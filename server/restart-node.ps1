# Restart the Node servers (Showdown battle server :8787, client static server
# :8791) so edited battle-server scripts load; the watchdog relaunches them.
#
#   .\restart-node.ps1 8791          # or 8787, or 8791,8787
#
# A Node server this shell can't find or stop (say, one in another session) is an
# error: nothing logs on as the owner by itself to restart it on this shell's behalf.
param([Parameter(Mandatory)][ValidateSet(8787, 8791)][int[]]$Port)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'port-check.ps1')
$timeoutSec = 90
$serverScripts = @{ 8787 = 'scripts\showdown.js'; 8791 = 'scripts\serve-client.js' }

function Get-ServerProcessId([int]$p)
{
    $serverScript = $serverScripts[$p]
    if (-not $serverScript) { throw "No server script is known for port $p." }
    Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
        Where-Object { $_.CommandLine -like "*$serverScript*" } |
        ForEach-Object { $_.ProcessId }
}

$down = @($Port | Where-Object { -not (Test-Listening $_) -and @(Get-ServerProcessId $_).Count -eq 0 })
if ($down.Count -gt 0) { throw "Port(s) $($down -join ', ') are not running, so there is nothing to restart." }

$stopped = @()
$unreachable = $false
foreach ($p in $Port) {
    $ids = @(Get-ServerProcessId $p)
    if ($ids.Count -eq 0) { $unreachable = $true; continue }
    foreach ($id in $ids) {
        & taskkill /T /F /PID $id | Out-Null
        if ($LASTEXITCODE -eq 0) { $stopped += $id } else { $unreachable = $true }
    }
}
if ($unreachable) { throw "Can't find or stop the Node servers on port(s) $($Port -join ', ')." }

$deadline = (Get-Date).AddSeconds($timeoutSec)
do {
    Start-Sleep -Seconds 1
    $waiting = @($stopped | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue }).Count -gt 0 -or
        @($Port | Where-Object { -not (Test-Listening $_) }).Count -gt 0
} while ($waiting -and (Get-Date) -lt $deadline)
if ($waiting) { throw "Port(s) $($Port -join ', ') did not come back on a new process within ${timeoutSec}s." }
Write-Host "Restarted port(s) $($Port -join ', ')."
