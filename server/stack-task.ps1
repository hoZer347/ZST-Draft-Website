# The scheduled task that reaches the running stack from outside a shell's job
# object, which kills anything the shell spawns when it closes. Dot-source it.
# The stack starts only at sign-in (the Startup .vbs runs start-server.ps1), in the
# user's own session, and the session task reaches it there. Nothing logs on as the
# owner by itself, so a leftover DraftLeagueBoot task is unregistered on sight.
$StackLegacyBootTaskName = 'DraftLeagueBoot'
$StackSessionTaskName = 'DraftLeagueSession'
$StackStartScript = Join-Path $PSScriptRoot 'start-server.ps1'
$StackWatchdogPidFile = Join-Path $PSScriptRoot '.watchdog.pid'

function Get-StackTaskName {
    return $StackSessionTaskName
}

function Test-StackOutOfReach {
    $watchdogId = [int](Get-Content $StackWatchdogPidFile -ErrorAction SilentlyContinue | Select-Object -First 1)
    $watchdog = if ($watchdogId) { Get-Process -Id $watchdogId -ErrorAction SilentlyContinue }
    return [bool]$watchdog -and $watchdog.SessionId -ne (Get-Process -Id $PID).SessionId
}

function Remove-StackBootTask {
    if (-not (Get-ScheduledTask -TaskName $StackLegacyBootTaskName -ErrorAction SilentlyContinue)) { return 'none' }
    Unregister-ScheduledTask -TaskName $StackLegacyBootTaskName -Confirm:$false
    return 'removed'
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
    if (-not (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue)) {
        Register-StackSessionTask
    }
    # The task ignores a start while a run (say, a deploy's) is still going.
    $busyUntil = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-ScheduledTask -TaskName $name).State -eq 'Running' -and (Get-Date) -lt $busyUntil) { Start-Sleep -Seconds 1 }
    Start-ScheduledTask -TaskName $name
    return $name
}
