# Boot-time task that runs start-server.ps1 before sign-in, so the sites survive a
# Windows Update restart (the Startup .vbs only fires at sign-in). Logs on as the
# owner with their stored password, never S4U: an S4U logon at boot locks the owner out
# of their DPAPI secrets. Self-elevates; re-run to update, and after a password change.

$ErrorActionPreference = 'Stop'
$me = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([Security.Principal.WindowsPrincipal]$me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $elevated = Start-Process conhost.exe -Verb RunAs -Wait -PassThru -ArgumentList `
        '--headless', 'powershell.exe', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`""
    exit $elevated.ExitCode
}

$taskName  = 'DraftLeagueBoot'
$start     = Join-Path $PSScriptRoot 'start-server.ps1'
$action    = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$start`"" `
    -WorkingDirectory $PSScriptRoot
$trigger   = New-ScheduledTaskTrigger -AtStartup
$settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew

$credential = Get-Credential -UserName $me.Name -Message 'Windows password for the Draft League boot task'
if (-not $credential) { exit 1 }
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger `
    -Settings $settings -User $me.Name -Password $credential.GetNetworkCredential().Password `
    -RunLevel Limited -Force | Out-Null

# Without this only admins may change the task, so the unelevated watchdog cannot re-enable it.
$allSecurityInfo = 0xF
$sid = $me.User.Value
$ace = "(A;;FA;;;$sid)"
$service = New-Object -ComObject 'Schedule.Service'
$service.Connect()
$task = $service.GetFolder('\').GetTask($taskName)
$sddl = $task.GetSecurityDescriptor($allSecurityInfo)
if (-not $sddl.Contains($ace)) {
    $saclAt = $sddl.IndexOf('S:')
    $sddl = if ($saclAt -ge 0) { $sddl.Insert($saclAt, $ace) } else { $sddl + $ace }
    $task.SetSecurityDescriptor($sddl, 0)
}
