# Tests for the watchdog, restart-node.ps1, deploy-live.ps1 and start-server.ps1. Run by WatchdogScriptTests in
# server.Tests, or alone: powershell -ExecutionPolicy Bypass -File server\test-watchdog.ps1
#
# Everything that could stop a process or start or register a scheduled task is
# replaced by a stub first, and the script refuses to go on unless every stub took effect.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$checks = 0
$liveSweepLoops = 50
$fakeProcessId = 999999
$stubbed = @(
    'taskkill', 'taskkill.exe', 'Stop-Process', 'Get-WmiObject', 'Get-CimInstance', 'Get-Process',
    'Get-ScheduledTask', 'Start-ScheduledTask', 'Enable-ScheduledTask', 'Disable-ScheduledTask', 'Get-ScheduledTaskInfo', 'Register-ScheduledTask', 'New-ScheduledTaskAction',
    'New-ScheduledTaskPrincipal', 'New-ScheduledTaskSettingsSet', 'Start-Sleep', 'Get-NetTCPConnection', 'netstat', 'node'
)

#region Helpers

function Assert-That($ok, [string]$what) {
    if (-not $ok) { throw "FAILED: $what" }
    $script:checks++
}

function Assert-Throws([scriptblock]$body, [string]$like, [string]$what) {
    try {
        & $body
    } catch {
        Assert-That ("$_" -like $like) "$what (threw: $_)"
        return
    }
    Assert-That $false "$what (did not throw)"
}

function Get-ScriptAst([string]$path) {
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
    Assert-That ($errors.Count -eq 0) "$path parses"
    return $ast
}

function Get-FunctionText([string]$path, [string]$name) {
    (Get-ScriptAst $path).FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)[0].Extent.Text
}

function Get-AssignmentText([string]$path, [string]$name) {
    (Get-ScriptAst $path).FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq "`$$name"
    }, $true)[0].Extent.Text
}

function Get-CodeText([string]$path) {
    $tokens = $null
    $errors = $null
    $null = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
    ($tokens | Where-Object { $_.Kind -ne 'Comment' } | ForEach-Object Text) -join ' '
}

function Test-SourcesPortCheck([string]$path) {
    @((Get-ScriptAst $path).FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.InvocationOperator -eq 'Dot' -and $node.Extent.Text -like '*port-check.ps1*'
    }, $true)).Count -gt 0
}

function Test-DefinesProbe([string]$path) {
    @((Get-ScriptAst $path).FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-Listening'
    }, $true)).Count -gt 0
}

#endregion

#region Stubs

# Loaded first, so a script's first scheduled-task call can't autoload the module over the stubs.
Import-Module ScheduledTasks
$ownerName = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$passwordPrincipal = [pscustomobject]@{ UserId = $ownerName; LogonType = 'Password' }
$global:stub = @{ Killed = @(); ExitCode = 0; TaskNames = @(); Registered = @(); Enabled = @(); Disabled = @(); TaskMissing = $false; TaskState = 'Ready'; TaskPrincipal = $passwordPrincipal; TaskLastResult = [uint32]0; EnableFails = $false }

function global:taskkill { $global:stub.Killed += ,$args[-1]; $global:LASTEXITCODE = $global:stub.ExitCode }
function global:taskkill.exe { taskkill @args }
function global:Stop-Process {
    param([Parameter(ValueFromPipeline)]$InputObject, $Id, [switch]$Force)
    process { $global:stub.Killed += ,$(if ($InputObject.Name) { $InputObject.Name } else { 'Stop-Process' }) }
}
function global:Get-WmiObject { $global:stub.Nodes }
function global:Get-CimInstance { $global:stub.Nodes }
function global:Get-Process {
    param($Name, $Id, $ErrorAction)
    if ($Name) { return @($global:stub.Processes | Where-Object { $_.Name -eq $Name }) }
    if ($Id -eq $PID) { return [pscustomobject]@{ SessionId = $global:stub.Session } }
    if ($Id) { return @($global:stub.Processes | Where-Object { $_.Id -eq $Id }) }
}
function global:Get-ScheduledTask {
    param($TaskName, $ErrorAction)
    if (-not $global:stub.TaskMissing) { [pscustomobject]@{ State = $global:stub.TaskState; Principal = $global:stub.TaskPrincipal } }
}
function global:Get-ScheduledTaskInfo {
    param($TaskName, $ErrorAction)
    if (-not $global:stub.TaskMissing) { [pscustomobject]@{ LastTaskResult = $global:stub.TaskLastResult } }
}
function global:Disable-ScheduledTask {
    param($TaskName)
    $global:stub.Disabled += ,$TaskName
    $global:stub.TaskState = 'Disabled'
    [pscustomobject]@{ State = 'Disabled' }
}
function global:Enable-ScheduledTask {
    param($TaskName)
    if ($global:stub.EnableFails) { throw 'Access is denied.' }
    $global:stub.Enabled += ,$TaskName
    $global:stub.TaskState = 'Ready'
    [pscustomobject]@{ State = 'Ready' }
}
function global:Start-ScheduledTask { param($TaskName) $global:stub.TaskNames += ,$TaskName; & $global:stub.StartTask }
function global:Register-ScheduledTask {
    param($TaskName, $Action, $Trigger, $Principal, $User, $Password, $RunLevel, $Settings, [switch]$Force)
    $global:stub.Registered += ,$TaskName
    $global:stub.TaskMissing = $false
}
function global:New-ScheduledTaskAction { [pscustomobject]@{ Arguments = "$args" } }
function global:New-ScheduledTaskPrincipal { [pscustomobject]@{ } }
function global:New-ScheduledTaskSettingsSet { [pscustomobject]@{ } }
function global:Start-Sleep { }
function global:Get-NetTCPConnection { throw 'read the TCP table' }
function global:netstat { throw 'read the TCP table' }
function global:node { & $global:stub.Node @args }

#endregion

$sandbox = Join-Path ([IO.Path]::GetTempPath()) "test-watchdog-$PID"
try {
    foreach ($name in $stubbed) {
        Assert-That ((Get-Command $name).ScriptBlock.File -eq $PSCommandPath) "$name is stubbed"
    }

    #region The scripts probe by connecting, through one function

    foreach ($file in Get-ChildItem $root -Filter *.ps1 | Where-Object Name -ne 'test-watchdog.ps1') {
        Assert-That ((Get-CodeText $file.FullName) -notmatch 'NetTCPConnection|netstat|GetActiveTcp') "$($file.Name) stays off the TCP table"
        Assert-That (($file.Name -eq 'port-check.ps1') -or -not (Test-DefinesProbe $file.FullName)) "$($file.Name) has no probe of its own"
    }
    Assert-That ((Get-CodeText (Join-Path $root 'keep-server-up.ps1')) -notmatch 'taskkill|Stop-Process|Kill') 'the watchdog has no way to stop a process'
    foreach ($name in 'keep-server-up.ps1', 'restart-node.ps1') {
        Assert-That (Test-SourcesPortCheck (Join-Path $root $name)) "$name sources port-check.ps1"
    }

    #endregion

    #region The boot task is kept enabled

    . (Join-Path $root 'stack-task.ps1')
    function Reset-BootTask([string]$state, $principal = $passwordPrincipal) {
        $global:stub.TaskMissing = $false
        $global:stub.TaskState = $state
        $global:stub.TaskPrincipal = $principal
        $global:stub.EnableFails = $false
        $global:stub.Enabled = @()
        $global:stub.Disabled = @()
        $global:stub.TaskLastResult = [uint32]0
    }

    Reset-BootTask 'Disabled'
    Assert-That ((Repair-StackBootTask) -eq 'enabled') 'a disabled boot task is reported as re-enabled'
    Assert-That (($global:stub.Enabled -join ',') -eq 'DraftLeagueBoot') 'a disabled boot task is re-enabled'
    Assert-That ((Repair-StackBootTask) -eq 'ok') 'a re-enabled boot task is left alone after'

    Reset-BootTask 'Ready'
    Assert-That ((Repair-StackBootTask) -eq 'ok') 'an enabled boot task is ok'
    Assert-That ($global:stub.Enabled.Count -eq 0) 'an enabled boot task is not touched'

    Reset-BootTask 'Running'
    Assert-That ((Repair-StackBootTask) -eq 'ok') 'a running boot task is ok'
    Assert-That ($global:stub.Enabled.Count -eq 0) 'a running boot task is not touched'

    Reset-BootTask 'Ready'
    $global:stub.TaskMissing = $true
    Assert-That ((Repair-StackBootTask) -eq 'missing') 'a missing boot task is reported, not registered'
    Assert-That ($global:stub.Registered.Count -eq 0) 'a missing boot task is not registered unelevated'

    Reset-BootTask 'Disabled'
    $global:stub.EnableFails = $true
    Assert-Throws { Repair-StackBootTask } '*denied*' 'a boot task that will not enable is an error'
    Reset-BootTask 'Ready'

    #endregion

    #region The boot task logs the owner on only with their password

    foreach ($logonType in 'S4U', 'Interactive', 'InteractiveOrPassword', 'None', 'ServiceAccount', 'Group', '') {
        $what = "a boot task logging on by '$logonType'"
        $principal = [pscustomobject]@{ UserId = $ownerName; LogonType = $logonType }
        Reset-BootTask 'Disabled' $principal
        Assert-That ((Repair-StackBootTask) -eq 'unsafe') "$what is reported unsafe"
        Assert-That ($global:stub.Enabled.Count -eq 0) "$what is never re-enabled"
        Assert-That ($global:stub.Disabled.Count -eq 0) "$what that is already disabled is left disabled"
        Reset-BootTask 'Ready' $principal
        Assert-That ((Repair-StackBootTask) -eq 'unsafe') "$what that is enabled is reported unsafe"
        Assert-That (($global:stub.Disabled -join ',') -eq 'DraftLeagueBoot') "$what that is enabled is disabled"
    }
    Reset-BootTask 'Disabled'
    Assert-That ((Repair-StackBootTask) -eq 'enabled') 'a disabled boot task logging on by password is re-enabled'
    Assert-That ($global:stub.Disabled.Count -eq 0) 'a boot task logging on by password is never disabled'
    Reset-BootTask 'Ready'

    $repoScripts = Get-ChildItem (Split-Path $root) -Recurse -Include *.ps1, *.psm1, *.xml, *.vbs, *.cmd -File |
        Where-Object { $_.FullName -notmatch '\\(node_modules|caches|\.git|bin|obj|run)\\' -and $_.FullName -ne $PSCommandPath }
    foreach ($file in $repoScripts) {
        $code = if ($file.Extension -in '.ps1', '.psm1') { Get-CodeText $file.FullName } else { Get-Content -Raw $file.FullName }
        Assert-That ($code -notmatch 'S4U') "$($file.Name) never registers an S4U logon"
    }

    $logonFailures = @{ 'a wrong password' = '8007052E'; 'an expired password' = '80070533'; 'a missing batch logon right' = '80070569' }
    foreach ($cause in $logonFailures.Keys) {
        $global:stub.TaskLastResult = [Convert]::ToUInt32($logonFailures[$cause], 16)
        Assert-That (Test-StackBootLogonFailed) "a boot task that failed to log on with $cause is flagged"
    }
    foreach ($result in '0', '41301', '1', '8007052F') {
        $global:stub.TaskLastResult = [Convert]::ToUInt32($result, 16)
        Assert-That (-not (Test-StackBootLogonFailed)) "a boot task that last ended with $result is not flagged as a logon failure"
    }
    $global:stub.TaskMissing = $true
    Assert-That (-not (Test-StackBootLogonFailed)) 'a missing boot task is not flagged as a logon failure'
    Reset-BootTask 'Ready'

    $install = Get-ScriptAst (Join-Path $root 'install-boot-task.ps1')
    $registers = @($install.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Register-ScheduledTask'
    }, $true))
    Assert-That ($registers.Count -eq 1) 'install-boot-task.ps1 registers one task'
    $bound = [System.Management.Automation.Language.StaticParameterBinder]::BindCommand($registers[0]).BoundParameters
    Assert-That (-not $bound.ContainsKey('Principal')) 'the boot task is registered with no passwordless principal'
    Assert-That ($bound.ContainsKey('User') -and $bound.ContainsKey('Password')) 'the boot task logs the owner on with their password'

    $loop = (Get-ScriptAst (Join-Path $root 'keep-server-up.ps1')).FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.WhileStatementAst]
    }, $true)[0]
    $repairs = @($loop.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Repair-StackBootTask'
    }, $true))
    Assert-That ($repairs.Count -gt 0) 'the watchdog loop checks the boot task'
    $loopTry = $loop.Body.Statements[0]
    foreach ($repair in $repairs) {
        $guard = $repair.Parent
        while ($guard -and $guard -isnot [System.Management.Automation.Language.TryStatementAst]) { $guard = $guard.Parent }
        Assert-That ($guard -and $guard -ne $loopTry -and $guard.CatchClauses.Count -gt 0) 'the boot task check has a catch of its own, so it never costs the loop its pass'
    }

    #endregion

    #region Test-Listening answers from a real connect

    . (Join-Path $root 'port-check.ps1')
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $openPort = $listener.LocalEndpoint.Port
    Assert-That (Test-Listening $openPort) 'an open port answers'

    #endregion

    #region Keep-Listening

    $watchdog = Join-Path $root 'keep-server-up.ps1'
    Invoke-Expression (Get-AssignmentText $watchdog 'missLimit')
    $alive = [pscustomobject]@{ Id = $fakeProcessId; HasExited = $false }
    $exited = [pscustomobject]@{ Id = $fakeProcessId; HasExited = $true }
    $launch = { $script:launched++; $alive }

    function Log($message) { $script:logged += $message }
    Invoke-Expression (Get-FunctionText $watchdog 'Keep-Listening')

    function Reset-Watch {
        $script:launches = @{}
        $script:misses = @{}
        $script:logged = @()
        $script:launched = 0
        $global:stub.Killed = @()
    }

    Reset-Watch
    $launches[$openPort] = $alive
    foreach ($i in 1..$liveSweepLoops) { $null = Keep-Listening $openPort 'server' $launch }
    Assert-That ($stub.Killed.Count -eq 0) 'a listening server is left alone'
    Assert-That ($launched -eq 0) 'a listening server is not launched again'
    $listener.Stop()
    Assert-That (-not (Test-Listening $openPort)) 'a closed port does not answer'

    function Test-Listening([int]$port) {
        $script:probe++
        return $script:probes[$script:probe - 1]
    }

    function Invoke-Probes([bool[]]$results) {
        $script:probes = $results
        $script:probe = 0
        foreach ($result in $results) { $null = Keep-Listening 1 'server' $launch }
    }

    Reset-Watch
    Invoke-Probes @($false, $false, $true, $false, $false, $true)
    Assert-That ($launched -eq 0) 'misses that are not consecutive never launch'

    Reset-Watch
    Invoke-Probes @($false, $false, $false)
    Assert-That ($launched -eq 1) 'three misses in a row launch once'
    Assert-That ($stub.Killed.Count -eq 0) 'nothing is killed for a server this watchdog did not launch'

    Invoke-Probes (@($false) * $liveSweepLoops)
    Assert-That ($stub.Killed.Count -eq 0) 'a launch that never answers is not killed'
    Assert-That ($launched -eq 1) 'a launch that is alive is not doubled'
    Assert-That (@($logged -like '*left running*').Count -eq 1) 'that is logged once'

    Reset-Watch
    $launches[1] = $alive
    Invoke-Probes @($false, $false, $false, $true, $false, $false, $false)
    Assert-That ($stub.Killed.Count -eq 0) 'a server that stops answering is not killed'
    Assert-That ($launched -eq 0) 'a server that stops answering is not replaced while alive'
    Assert-That (@($logged -like '*left running*').Count -eq 2) 'each silence is logged'

    Reset-Watch
    $launches[1] = $exited
    Invoke-Probes @($false, $false, $false)
    Assert-That ($launched -eq 1) 'a launch that exited is relaunched'
    Assert-That ($logged -like '*relaunched*') 'that relaunch is logged'
    $launches[1] = $exited
    Invoke-Probes @($false, $false)
    Assert-That ($launched -eq 1) 'a relaunch needs fresh misses'
    Invoke-Probes @($false)
    Assert-That ($launched -eq 2) 'a third fresh miss relaunches'

    #endregion

    #region Start-Showdown captures each launch

    $extraLogs = 3
    $showdownLogs = Join-Path ([IO.Path]::GetTempPath()) "showdown-logs-test-$PID"
    $showdownDir = [IO.Path]::GetTempPath()
    $node = 'node'
    Invoke-Expression (Get-AssignmentText $watchdog 'showdownLogKeep')
    Invoke-Expression (Get-FunctionText $watchdog 'Start-Showdown')
    function Start-Process { $script:launchArguments = $args; [pscustomobject]@{ Id = $fakeProcessId; HasExited = $false } }

    try {
        $showdownRun = @(Start-Showdown)
        Assert-That ($showdownRun.Count -eq 1 -and $showdownRun[0].Id -eq $fakeProcessId) 'Start-Showdown returns only the process'
        Assert-That (Test-Path $showdownLogs) 'the log folder is created'
        $logArguments = @($launchArguments | Where-Object { "$_" -like "$showdownLogs*" })
        Assert-That ($logArguments.Count -eq 2) 'stdout and stderr each go to a file'
        Assert-That ($logArguments[0] -like '*.out.log' -and $logArguments[1] -like '*.err.log') 'the files are named for their stream'

        $oldLogs = $showdownLogKeep + $extraLogs
        Remove-Item (Join-Path $showdownLogs '*') -Force
        foreach ($i in 1..$oldLogs) { Set-Content (Join-Path $showdownLogs ('{0:d4}.out.log' -f $i)) '' }
        $null = Start-Showdown
        $kept = @(Get-ChildItem $showdownLogs -Filter '*.log' | Sort-Object Name)
        Assert-That ($kept.Count -eq $showdownLogKeep) 'old logs are pruned'
        Assert-That ($kept[-1].Name -eq ('{0:d4}.out.log' -f $oldLogs)) 'the newest logs are kept'
    } finally {
        Remove-Item function:Start-Process
        Remove-Item $showdownLogs -Recurse -Force -ErrorAction SilentlyContinue
    }

    #endregion

    #region restart-node.ps1 runs unmodified against stubs

    $null = New-Item -ItemType Directory -Path $sandbox
    Copy-Item (Join-Path $root 'restart-node.ps1') $sandbox
    Copy-Item (Join-Path $root 'stack-task.ps1') $sandbox
    Set-Content (Join-Path $sandbox 'port-check.ps1') 'function Test-Listening([int]$port) { & $global:stub.PortAnswers $port }'
    $restart = Join-Path $sandbox 'restart-node.ps1'
    $flag = Join-Path $sandbox '.node-restart-requested'

    function Reset-Restart {
        $global:stub.Killed = @()
        $global:stub.ExitCode = 0
        $global:stub.Session = 1
        $global:stub.PortAnswers = { $true }
        $global:stub.Handoffs = @()
        $global:stub.TaskNames = @()
        $global:stub.Processes = @([pscustomobject]@{ Name = 'powershell'; Id = $fakeProcessId; SessionId = 0 })
        Set-Content (Join-Path $sandbox '.watchdog.pid') "$fakeProcessId"
        $global:stub.StartTask = {
            $global:stub.Handoffs += (Get-Content $flag -Raw).Trim()
            Remove-Item $flag -Force
        }
        $global:stub.Nodes = @(
            [pscustomobject]@{ ProcessId = 101; CommandLine = '"node.exe" scripts\serve-client.js' },
            [pscustomobject]@{ ProcessId = 102; CommandLine = '"node.exe" scripts\showdown.js' },
            [pscustomobject]@{ ProcessId = 103; CommandLine = '"node.exe" something-else.js' }
        )
        Remove-Item $flag -Force -ErrorAction SilentlyContinue
    }

    Reset-Restart
    & $restart -Port 8791 6>$null
    Assert-That (($stub.Killed -join ',') -eq '101') 'only the named server is stopped'
    Assert-That ($stub.Handoffs.Count -eq 0) 'a stop that works needs no handoff'

    Reset-Restart
    Assert-Throws { & $restart -Port 8080 } '*8080*' 'a port with no server script is refused'
    Assert-That ($stub.Killed.Count -eq 0) 'a refused port stops nothing'

    Reset-Restart
    $stub.Session = 0
    $stub.Nodes = @()
    $stub.PortAnswers = { $false }
    Assert-Throws { & $restart -Port 8791 } '*not running*' 'a port with no server is an error, not a restart'
    Assert-That ($stub.Killed.Count -eq 0) 'a port with no server stops nothing'

    Reset-Restart
    $stub.Session = 0
    $stub.PortAnswers = { $stub.Killed.Count -gt 0 }
    & $restart -Port 8791 6>$null
    Assert-That (($stub.Killed -join ',') -eq '101') 'a hung server is stopped on request'

    Reset-Restart
    $stub.Nodes = @()
    $stub.PortAnswers = { $stub.Handoffs.Count -gt 0 }
    & $restart -Port 8791 6>$null
    Assert-That (($stub.Handoffs -join ',') -eq '8791') 'a hung server out of reach goes to the boot task'

    Reset-Restart
    $stub.Nodes = @()
    & $restart -Port 8791 6>$null
    Assert-That (($stub.Handoffs -join ',') -eq '8791') 'a session 0 stack is handed to the boot task once'
    Assert-That ($stub.Killed.Count -eq 0) 'the handoff stops nothing itself'

    Reset-Restart
    $stub.ExitCode = 1
    & $restart -Port 8791 6>$null
    Assert-That (($stub.Handoffs -join ',') -eq '8791') 'a denied stop is handed to the boot task once'

    Reset-Restart
    $stub.Nodes = @()
    $stub.Session = 0
    Assert-Throws { & $restart -Port 8791 } '*find or stop*' 'session 0 reports what it cannot find'
    Assert-That (-not (Test-Path $flag)) 'session 0 does not hand off to itself'

    Reset-Restart
    $stub.Nodes = @()
    $stub.StartTask = { throw 'task is gone' }
    Assert-Throws { & $restart -Port 8791 } '*DraftLeagueBoot*' 'a task that will not start is an error'
    Assert-That (-not (Test-Path $flag)) 'that failure leaves no flag behind'

    Reset-Restart
    $stub.Processes[0].SessionId = 1
    $stub.Nodes = @()
    Assert-Throws { & $restart -Port 8791 } '*find or stop*' 'a stack in this session that cannot be found is an error'
    Assert-That ($stub.TaskNames.Count -eq 0) 'a stack in this session is never handed to a task'

    Reset-Restart
    $stub.Processes[0].SessionId = 1
    $stub.ExitCode = 1
    Assert-Throws { & $restart -Port 8791 } '*find or stop*' 'a denied stop in this session is an error'
    Assert-That ($stub.TaskNames.Count -eq 0) 'a denied stop in this session is never handed off'

    Reset-Restart
    $serverScripts = @{}
    Invoke-Expression (Get-FunctionText $restart 'Get-ServerProcessId')
    Assert-Throws { Get-ServerProcessId 8791 } '*No server script*' 'an unmapped port never matches every node.exe'

    #endregion

    #region deploy-live.ps1 runs unmodified against stubs

    $tree = Join-Path $sandbox 'tree'
    $treeServer = Join-Path $tree 'server'
    $treeBattle = Join-Path $tree 'battle-server'
    foreach ($dir in 'server', 'battle-server\lib', 'battle-server\showdown-config\chat-plugins', 'battle-server\scripts',
        'battle-server\client\caches\pokemon-showdown\dist\sim', '.cloudflared') {
        $null = New-Item -ItemType Directory -Path (Join-Path $tree $dir)
    }
    foreach ($file in 'keep-server-up.ps1', 'port-check.ps1', 'live-code.ps1', 'deploy-live.ps1', 'start-server.ps1',
        'archive-site.ps1', 'deploy-run.ps1', 'stack-task.ps1') {
        Copy-Item (Join-Path $root $file) $treeServer
    }
    Set-Content (Join-Path $treeServer 'port-check.ps1') 'function Test-Listening([int]$port) { & $global:stub.PortAnswers $port }'
    Set-Content (Join-Path $treeServer 'restart-node.ps1') 'param([int[]]$Port) & $global:stub.Restart $Port'
    $engineFile = 'client\caches\pokemon-showdown\dist\sim\battle.js'
    foreach ($file in 'lib\engine.js', 'lib\showdown-config.js', 'lib\client-shell.js', 'lib\seed-teams.js', 'lib\roster-teambuilder.js',
        'lib\roster-tera.js', 'lib\auto-login.js', 'showdown-config\custom-megas.js', 'showdown-config\chat-plugins\draft-chat.js',
        'scripts\showdown.js', 'scripts\serve-client.js', $engineFile) {
        Set-Content (Join-Path $treeBattle $file) $file
    }
    Set-Content (Join-Path $tree '.cloudflared\config.yml') 'protocol: http2'
    $realProfile = $env:USERPROFILE
    $env:USERPROFILE = $tree
    try {
        . (Join-Path $treeServer 'live-code.ps1')
        $deploy = Join-Path $treeServer 'deploy-live.ps1'
        $treeLog = Join-Path $treeServer 'keep-server-up.log'
        $liveStart = Get-Date '2026-10-31T09:00:00'
        $liveNames = 'watchdog', 'tunnel', '8787', '8791'
        $tunnelRequest = Join-Path $treeServer '.tunnel-restart-requested'

        function Set-Stamps {
            $global:stub.Nodes = @([pscustomobject]@{ ProcessId = $fakeProcessId; CreationDate = $liveStart })
            foreach ($name in $liveNames) { Write-LiveStamp $name $fakeProcessId (Get-CodeHash $name) }
        }

        function Reset-Deploy {
            $global:stub.Killed = @()
            $global:stub.PortAnswers = { $true }
            $global:stub.Battles = 0
            $global:stub.HoldExit = 0
            $global:stub.Tasks = 0
            $global:stub.Restarts = @()
            $global:stub.Holds = 0
            $global:stub.TunnelRequested = $false
            $global:stub.TaskNames = @()
            $global:stub.Registered = @()
            $global:stub.TaskMissing = $false
            $global:stub.Processes = @([pscustomobject]@{ Name = 'powershell'; Id = $fakeProcessId; SessionId = 0 })
            Set-Content (Join-Path $treeServer '.watchdog.pid') "$fakeProcessId"
            $global:stub.StartTask = { $global:stub.Tasks++; $global:stub.TunnelRequested = Test-Path $tunnelRequest }
            $global:stub.Restart = { param($ports) $global:stub.Restarts += ,($ports -join ',') }
            $global:stub.Node = {
                if ($args[1] -eq 'battles') {
                    $global:LASTEXITCODE = 0
                    return "$($global:stub.Battles)"
                }
                $global:stub.Holds++
                $global:LASTEXITCODE = $global:stub.HoldExit
            }
            Set-Content (Join-Path $treeServer '.watchdog.alive') 'now'
            Set-Content $treeLog 'relaunched server'
            foreach ($file in 'scripts\showdown.js', 'lib\auto-login.js', $engineFile) { Set-Content (Join-Path $treeBattle $file) $file }
            Set-Content $tunnelConfig 'protocol: http2'
            Set-Stamps
        }

        function Invoke-Deploy {
            param([switch]$Force)
            & $deploy -Force:$Force -HoldSeconds 1 -TimeoutSec 1 6>$null
            $LASTEXITCODE
        }

        Reset-Deploy
        Assert-That ((Invoke-Deploy) -eq 0) 'a current stack passes'
        Assert-That (($stub.Tasks -eq 0) -and ($stub.Restarts.Count -eq 0)) 'a current stack restarts nothing'
        Assert-That ($stub.Holds -eq 1) 'a pass holds sockets through the tunnel'

        Reset-Deploy
        Set-Content (Join-Path $treeBattle 'scripts\showdown.js') 'changed'
        Assert-That ((Get-StaleReason '8787') -like '*changed*') 'an edited script makes its server stale'
        Assert-That (-not (Get-StaleReason '8791')) 'a server is not stale over a file it does not load'
        $stub.Battles = 2
        Assert-That ((Invoke-Deploy) -eq 1) 'a live battle refuses the restart'
        Assert-That ($stub.Restarts.Count -eq 0) 'a live battle restarts nothing'

        Assert-That ((Invoke-Deploy -Force) -eq 1) 'a restart that leaves old code running fails the deploy'
        Assert-That (($stub.Restarts -join ';') -eq '8787') 'only the stale server is restarted'
        Assert-That ($stub.Holds -eq 0) 'a stale server is never held'

        Reset-Deploy
        Set-Content (Join-Path $treeBattle 'scripts\showdown.js') 'changed'
        $stub.Restart = { param($ports) Write-LiveStamp '8787' $fakeProcessId (Get-CodeHash '8787') }
        Assert-That ((Invoke-Deploy) -eq 0) 'a restart that loads the new code passes'

        Reset-Deploy
        Remove-Item (Join-Path $liveDir 'tunnel.json')
        Assert-That ((Get-StaleReason 'tunnel') -like '*no stamp*') 'a process with no stamp is stale'
        Assert-That ((Invoke-Deploy) -eq 1) 'a boot task that replaces nothing fails the deploy'
        Assert-That ($stub.Tasks -eq 1) 'a stale tunnel goes to the boot task'
        Assert-That $stub.TunnelRequested 'a stale tunnel is requested of the boot task'
        Assert-That (-not (Test-Path $tunnelRequest)) 'a failed deploy leaves no request behind'

        Reset-Deploy
        $archiveSite = Join-Path $treeServer 'archive-site.ps1'
        $realArchiveSite = Get-Content $archiveSite -Raw
        Set-Content $archiveSite "$realArchiveSite " -NoNewline
        Assert-That ((Get-StaleReason 'watchdog') -like '*changed*') 'an edited archive-site.ps1 makes the watchdog stale'
        Set-Content $archiveSite $realArchiveSite -NoNewline

        Reset-Deploy
        Set-Content $tunnelConfig 'protocol: quic'
        Assert-That ((Get-StaleReason 'tunnel') -like '*changed*') 'an edited tunnel config makes the tunnel stale'
        $stub.Battles = 1
        Assert-That ((Invoke-Deploy) -eq 1) 'a live battle refuses a tunnel restart'
        Assert-That ($stub.Tasks -eq 0) 'a live battle never reaches the boot task'

        Reset-Deploy
        Remove-Item (Join-Path $liveDir 'watchdog.json')
        $null = Invoke-Deploy
        Assert-That (($stub.Tasks -eq 1) -and -not $stub.TunnelRequested) 'a stale watchdog alone leaves the tunnel running'
        Assert-That (($stub.TaskNames -join ',') -eq 'DraftLeagueBoot') 'a session 0 watchdog is replaced through the boot task'

        Reset-Deploy
        $stub.Processes[0].SessionId = 1
        Remove-Item (Join-Path $liveDir 'watchdog.json')
        $null = Invoke-Deploy
        Assert-That (($stub.TaskNames -join ',') -eq 'DraftLeagueSession') 'a watchdog in the signed-in session is replaced through the session task'
        Assert-That ($stub.Registered.Count -eq 0) 'an existing session task is not registered again'

        Reset-Deploy
        $stub.Processes[0].SessionId = 1
        $stub.TaskMissing = $true
        Remove-Item (Join-Path $liveDir 'watchdog.json')
        $null = Invoke-Deploy
        Assert-That (($stub.Registered -join ',') -eq 'DraftLeagueSession') 'a missing session task is registered on first use'
        Assert-That (($stub.TaskNames -join ',') -eq 'DraftLeagueSession') 'the registered session task is started'

        Reset-Deploy
        Set-Content (Join-Path $treeBattle 'lib\auto-login.js') 'changed'
        Assert-That (-not (Get-StaleReason '8787')) 'a client library leaves the battle server current'
        Assert-That ((Get-StaleReason '8791') -like '*changed*') 'a client library makes the client server stale'

        Reset-Deploy
        Set-Content (Join-Path $treeBattle $engineFile) 'rebuilt'
        Assert-That ((Get-StaleReason '8787') -like '*changed*') 'a rebuilt engine makes the battle server stale'

        Reset-Deploy
        $stub.Nodes = @([pscustomobject]@{ ProcessId = $fakeProcessId; CreationDate = $liveStart.AddSeconds(1) })
        Assert-That ((Get-StaleReason '8791') -like '*reused*') 'a reused pid is stale'
        $stub.Nodes = @()
        Assert-That ((Get-StaleReason '8791') -like '*gone*') 'a dead process is stale'

        Reset-Deploy
        $stub.HoldExit = 1
        Assert-That ((Invoke-Deploy) -eq 1) 'a socket closing during the hold fails the deploy'

        Reset-Deploy
        $stub.Node = {
            $global:LASTEXITCODE = 0
            if ($args[1] -eq 'hold') { Add-Content $treeLog 'relaunched showdown server' }
        }
        Assert-That ((Invoke-Deploy) -eq 1) 'a relaunch during the hold fails the deploy'

        Reset-Deploy
        $stub.Node = {
            $global:LASTEXITCODE = 0
            if ($args[1] -eq 'hold') { Set-Content (Join-Path $treeBattle 'scripts\showdown.js') 'changed' }
        }
        Assert-That ((Invoke-Deploy) -eq 1) 'a save during the hold fails the deploy'

        Reset-Deploy
        $stub.PortAnswers = { param($port) $port -ne 8791 }
        Assert-That ((Invoke-Deploy) -eq 1) 'a port that stops answering fails the deploy'

        Reset-Deploy
        $global:stub.PortChecks = 0
        $stub.PortAnswers = { param($port) if ($port -ne 8791) { return $true }; $global:stub.PortChecks++; $global:stub.PortChecks -gt 1 }
        Assert-That ((Invoke-Deploy) -eq 0) 'a port still relaunching passes once it answers within the timeout'

        #region the archive is checked once it is set up

        $archiveRun = Join-Path $sandbox 'ZST 4\server\run'
        $null = New-Item -ItemType Directory -Path $archiveRun
        Set-Content (Join-Path $archiveRun 'DraftLeagueArchive.exe') ''
        try {
            Reset-Deploy
            Assert-That ((Invoke-Deploy) -eq 0) 'an answering archive passes'

            Reset-Deploy
            $stub.PortAnswers = { param($port) $port -ne 5212 }
            Assert-That ((Invoke-Deploy) -eq 1) 'an archive that stops answering fails the deploy'
        } finally {
            Remove-Item (Join-Path $sandbox 'ZST 4') -Recurse -Force
        }

        Reset-Deploy
        $stub.PortAnswers = { param($port) $port -ne 5212 }
        Assert-That ((Invoke-Deploy) -eq 0) 'a missing archive is not checked'

        #endregion

        #region deploy-run.ps1 -Archive leaves the live server alone

        $archiveServer = Join-Path $sandbox 'ZST 4\server'
        $archiveBuild = Join-Path $archiveServer 'bin\Debug\net9.0'
        $null = New-Item -ItemType Directory -Path $archiveBuild
        foreach ($file in 'DraftLeague.Web.dll', 'DraftLeague.Web.exe') { Set-Content (Join-Path $archiveBuild $file) $file }
        $deployRun = Join-Path $treeServer 'deploy-run.ps1'
        try {
            $stub.Killed = @()
            $stub.Processes = @(
                [pscustomobject]@{ Name = 'DraftLeagueLive'; Id = $fakeProcessId },
                [pscustomobject]@{ Name = 'DraftLeagueArchive'; Id = $fakeProcessId + 1 }
            )
            & $deployRun -Archive 6>$null
            Assert-That (($stub.Killed -join ',') -eq 'DraftLeagueArchive') 'only the archive is stopped'
            Assert-That (Test-Path (Join-Path $archiveServer 'run\DraftLeagueArchive.exe')) 'the archive runs as its own renamed exe'
            Assert-That (-not (Test-Path (Join-Path $archiveServer 'run\DraftLeagueLive.exe'))) 'the archive never gets the live name'
            Assert-That (-not (Test-Path (Join-Path $treeServer '.archive-paused'))) 'the archive pause flag is cleared'
            Assert-That (-not (Test-Path (Join-Path $treeServer '.server-paused'))) 'the live server is never paused'
            Assert-That (-not (Test-Path (Join-Path $treeServer 'run'))) 'the live run folder is untouched'
        } finally {
            $stub.Processes = @()
            Remove-Item (Join-Path $sandbox 'ZST 4') -Recurse -Force
        }

        #endregion

        #region Start-Stamped never costs the watchdog its pass

        Invoke-Expression (Get-FunctionText (Join-Path $treeServer 'keep-server-up.ps1') 'Start-Stamped')
        $stampedProcess = [pscustomobject]@{ Id = $fakeProcessId; HasExited = $false }

        Reset-Deploy
        Remove-Item (Join-Path $liveDir 'tunnel.json')
        $stamped = @(Start-Stamped 'tunnel' { $stampedProcess })
        Assert-That (($stamped.Count -eq 1) -and ($stamped[0].Id -eq $fakeProcessId)) 'Start-Stamped returns only the process'
        Assert-That (-not (Get-StaleReason 'tunnel')) 'a launch stamps its process'

        Remove-Item (Join-Path $liveDir 'tunnel.json')
        $stub.Nodes = @()
        $logged = @()
        $stamped = @(Start-Stamped 'tunnel' { $stampedProcess })
        Assert-That ($stamped[0].Id -eq $fakeProcessId) 'a process that dies at once is still returned'
        Assert-That ("$logged" -like '*could not stamp tunnel*') 'a failed stamp is logged'

        Reset-Deploy
        Remove-Item $tunnelConfig
        $logged = @()
        $stamped = @(Start-Stamped 'tunnel' { $stampedProcess })
        Assert-That ($stamped[0].Id -eq $fakeProcessId) 'a missing source file does not stop the launch'
        Assert-That ("$logged" -like '*could not hash tunnel*') 'a failed hash is logged'

        #endregion

        #region start-server.ps1 runs unmodified against stubs

        function global:Invoke-WebRequest { [pscustomobject]@{ StatusCode = 200 } }
        function global:Start-Process { $global:stub.Started++ }
        Assert-That ((Get-Command Invoke-WebRequest).CommandType -eq 'Function') 'the web request is stubbed'
        Assert-That ((Get-Command Start-Process).CommandType -eq 'Function') 'the process start is stubbed'
        $boot = Join-Path $treeServer 'start-server.ps1'

        function Reset-Boot {
            Reset-Deploy
            $global:stub.Started = 0
            $global:stub.Processes = @(
                [pscustomobject]@{ Name = 'cloudflared'; Id = $fakeProcessId + 1 },
                [pscustomobject]@{ Name = 'powershell'; Id = $fakeProcessId }
            )
            Set-Content (Join-Path $treeServer '.watchdog.pid') "$fakeProcessId"
        }

        try {
            Reset-Boot
            & $boot 6>$null
            Assert-That (($stub.Killed.Count -eq 0) -and ($stub.Started -eq 0)) 'a current stack is left alone'

            Reset-Boot
            Remove-Item (Join-Path $liveDir 'tunnel.json')
            & $boot 6>$null
            Assert-That ($stub.Killed.Count -eq 0) 'a handoff alone leaves a stale tunnel running'

            Reset-Boot
            Set-Content $tunnelRequest ''
            & $boot 6>$null
            Assert-That ($stub.Killed.Count -eq 1) 'a tunnel request stops the tunnel'
            Assert-That (-not (Test-Path $tunnelRequest)) 'a tunnel request is cleared'

            Reset-Boot
            Set-Content (Join-Path $treeServer 'live-code.ps1') ((Get-Content (Join-Path $treeServer 'live-code.ps1') -Raw) + ' ')
            & $boot 6>$null
            Assert-That (($stub.Killed.Count -eq 1) -and ($stub.Started -eq 1)) 'a stale watchdog is replaced'

            Reset-Boot
            $stub.Nodes = @([pscustomobject]@{ ProcessId = $fakeProcessId; CreationDate = $liveStart.AddSeconds(1) })
            & $boot 6>$null
            Assert-That (($stub.Killed.Count -eq 0) -and ($stub.Started -eq 1)) 'a reused pid is never stopped, and a watchdog starts'

            $realDeployRun = Get-Content $deployRun -Raw
            Set-Content $deployRun 'param([switch]$Archive) $global:stub.Deploys += ,[bool]$Archive'
            try {
                foreach ($target in 'archive', 'live') {
                    Reset-Boot
                    $stub.Deploys = @()
                    Set-Content (Join-Path $treeServer '.deploy-requested') $target
                    Set-Content (Join-Path $treeServer '.archive-paused') ''
                    & $boot 6>$null
                    Assert-That (($stub.Deploys -join ',') -eq "$($target -eq 'archive')") "a $target deploy request runs that deploy"
                    Assert-That (-not (Test-Path (Join-Path $treeServer '.deploy-requested'))) "a $target deploy request is cleared"
                    Assert-That (-not (Test-Path (Join-Path $treeServer '.archive-paused'))) 'a stale archive pause flag is cleared at boot'
                }
            } finally {
                Set-Content $deployRun $realDeployRun -NoNewline
            }
        } finally {
            Remove-Item Function:\Invoke-WebRequest, Function:\Start-Process -ErrorAction SilentlyContinue
        }

        #endregion
    } finally {
        $env:USERPROFILE = $realProfile
    }

    #endregion
} finally {
    foreach ($name in $stubbed) {
        Remove-Item "Function:\$name" -ErrorAction SilentlyContinue
    }
    Remove-Variable stub -Scope Global -ErrorAction SilentlyContinue
    Remove-Item $sandbox -Recurse -Force -ErrorAction SilentlyContinue
}

"$checks checks passed"
