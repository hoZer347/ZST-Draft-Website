# The scheduled task that reaches the running stack from outside a shell's job
# object, which kills anything the shell spawns when it closes. Dot-source it.
# The boot task owns a stack started at boot (session 0); the session task owns one
# started at sign-in by the Startup .vbs (the user's own session), and is registered
# on first use without elevation.
$StackBootTaskName = 'DraftLeagueBoot'
$StackSessionTaskName = 'DraftLeagueSession'
$StackBootSessionId = 0
$StackStartScript = Join-Path $PSScriptRoot 'start-server.ps1'
$StackWatchdogPidFile = Join-Path $PSScriptRoot '.watchdog.pid'

function Get-StackTaskName {
    $watchdogId = [int](Get-Content $StackWatchdogPidFile -ErrorAction SilentlyContinue | Select-Object -First 1)
    $watchdog = if ($watchdogId) { Get-Process -Id $watchdogId -ErrorAction SilentlyContinue }
    if ($watchdog -and $watchdog.SessionId -eq $StackBootSessionId) { return $StackBootTaskName }
    return $StackSessionTaskName
}

function Repair-StackBootTask {
    $task = Get-ScheduledTask -TaskName $StackBootTaskName -ErrorAction SilentlyContinue
    if (-not $task) { return 'missing' }
    if ($task.State -eq 'Disabled') {
        Enable-ScheduledTask -TaskName $StackBootTaskName | Out-Null
        return 'enabled'
    }
    return 'ok'
}

function Register-StackSessionTask {
    $me = [Security.Principal.WindowsIdentity]::GetCurrent()
    $action = New-ScheduledTaskAction -Execute 'conhost.exe' `
        -Argument "--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$StackStartScript`"" `
        -WorkingDirectory $PSScriptRoot
    $principal = New-ScheduledTaskPrincipal -UserId $me.Name -LogonType Interactive -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) `
        -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $StackSessionTaskName -Action $action `
        -Principal $principal -Settings $settings -Force | Out-Null
}

function Start-StackTask([int]$TimeoutSec) {
    $name = Get-StackTaskName
    if ($name -eq $StackSessionTaskName -and -not (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue)) {
        Register-StackSessionTask
    }
    # The task ignores a start while a run (say, a deploy's) is still going.
    $busyUntil = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-ScheduledTask -TaskName $name).State -eq 'Running' -and (Get-Date) -lt $busyUntil) { Start-Sleep -Seconds 1 }
    Start-ScheduledTask -TaskName $name
    return $name
}
