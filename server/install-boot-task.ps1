# Boot-time task that runs start-server.ps1 before sign-in, so the sites survive a
# Windows Update restart (the Startup .vbs only fires at sign-in). S4U: no stored
# password, no network shares. Self-elevates; re-run to update.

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
$principal = New-ScheduledTaskPrincipal -UserId $me.Name -LogonType S4U -RunLevel Limited
$settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Force | Out-Null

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
