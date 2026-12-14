<#
.SYNOPSIS
Stages and starts the demo season stack, then runs the season (tools/demo-season/run.js).

.DESCRIPTION
Everything lives under the data root (env DRAFTLEAGUE_DEMO_ROOT, default %LOCALAPPDATA%\DraftLeague\demo-season):
the staged site copy, the demo database, state.json (ports, report secret) and the logs. It never touches the
live ports or the live site. Safe to run again: healthy processes are skipped. Every start refreshes the staged code
from the repo (web always; battle-server when neither Node server is running; the .NET server when it is not
running), keeping the client, node_modules and runtime state; only -Restage stages everything from scratch.

  -Restage      stop the stack, rebuild and copy the whole site again, client and node_modules included
  -Stop         stop only this data root's processes and detached tasks
  -Detach       run this script as a throwaway scheduled task so it outlives the calling shell
  -NoSeason     start the stack, wait for health, but do not run the season driver

Env: DRAFTLEAGUE_DEMO_ROOT, DRAFTBOT_DIR, DEMO_BATTLE_SERVER_SOURCE (a battle-server folder holding the
gitignored client and node_modules, read only; default is the git common dir's battle-server).
#>
[CmdletBinding()]
param(
    [switch]$Restage,
    [switch]$Stop,
    [switch]$Detach,
    [switch]$NoSeason,
    [string]$TaskName = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$DataRoot = if ($env:DRAFTLEAGUE_DEMO_ROOT) { [IO.Path]::GetFullPath($env:DRAFTLEAGUE_DEMO_ROOT) } else { Join-Path $env:LOCALAPPDATA 'DraftLeague\demo-season' }
$SiteDir = Join-Path $DataRoot 'site'
$LogDir = Join-Path $DataRoot 'logs'
$DetachedLog = Join-Path $LogDir 'start.log'
$RunScript = Join-Path $PSScriptRoot 'run.js'
$RelayScript = Join-Path $PSScriptRoot 'lib\relay.js'
$ConfigFile = Join-Path $DataRoot 'demo-season.json'
$StagedMarker = Join-Path $SiteDir '.staged'
$LoopbackHost = '127.0.0.1'
$ReservedPorts = @(5211, 5212, 5199, 8787, 8791)
$HealthTimeoutSeconds = 180
$HealthPollMilliseconds = 1000
$CpuFraction = 0.8
$RobocopyFailure = 8
$TaskPrefix = 'DraftLeagueDemoSeason'
$RootKeyLength = 8
$ForwardedVariables = @('DRAFTLEAGUE_DEMO_ROOT', 'DRAFTBOT_DIR', 'DEMO_BATTLE_SERVER_SOURCE')
$OwnedProcessNames = @('node.exe', 'DraftLeague.Web.exe', 'dotnet.exe', 'Decide.exe', 'DraftDecide.exe', 'BuildHost.exe')
$ProfileSyncMinutes = 60000
$KeptBattleServerPaths = @('node_modules', 'client', 'logs', 'data')
$KeptBattleServerFiles = @('.report-secret')

function Invoke-Native {
    param([string]$File, [string[]]$Arguments, [string]$WorkingDirectory = $PWD.Path)
    Push-Location $WorkingDirectory
    try {
        & $File @Arguments
        if ($LASTEXITCODE -ne 0) { throw "$File $($Arguments -join ' ') failed with exit code $LASTEXITCODE" }
    } finally { Pop-Location }
}

function Test-OwnedCommandLine {
    param([string]$CommandLine, [string]$Root)
    $CommandLine -match ([regex]::Escape($Root) + '(?=[\\"''\s]|$)')
}

function Get-OwnedProcesses {
    Get-CimInstance Win32_Process |
        Where-Object { $_.ProcessId -ne $PID -and $OwnedProcessNames -contains $_.Name -and $_.CommandLine -and (Test-OwnedCommandLine $_.CommandLine $DataRoot) }
}

function Get-RootTaskPrefix {
    param([string]$Root)
    $bytes = [Text.Encoding]::UTF8.GetBytes($Root.TrimEnd('\').ToLowerInvariant())
    $hash = [Security.Cryptography.SHA256]::Create().ComputeHash($bytes)
    $key = (($hash | ForEach-Object { $_.ToString('x2') }) -join '').Substring(0, $RootKeyLength)
    "$TaskPrefix-$key-"
}

function Test-OwnedProcess {
    param([string]$Needle)
    [bool](Get-OwnedProcesses | Where-Object { $_.CommandLine.Contains($Needle) })
}

function Stop-Stack {
    foreach ($task in Get-ScheduledTask -TaskName "$(Get-RootTaskPrefix $DataRoot)*" -ErrorAction SilentlyContinue) {
        if ($task.TaskName -ne $TaskName) {
            Stop-ScheduledTask -InputObject $task -ErrorAction SilentlyContinue
            Unregister-ScheduledTask -InputObject $task -Confirm:$false
        }
    }
    $owned = @(Get-OwnedProcesses)
    foreach ($process in $owned) { Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue }
    Write-Host "stopped $($owned.Count) demo process(es)"
}

function Get-FreshPorts {
    $ours = @()
    $stateFile = Join-Path $DataRoot 'state.json'
    if ((Test-Path $stateFile) -and (Get-OwnedProcesses)) {
        $ours = @((Get-Content $stateFile -Raw | ConvertFrom-Json).Ports.PSObject.Properties.Value)
    }
    $arguments = @($RunScript, '--prepare')
    if ($ours.Count -gt 0) { $arguments += @('--ours', ($ours -join ',')) }
    $json = & node @arguments
    if ($LASTEXITCODE -ne 0) { throw "run.js --prepare failed with exit code $LASTEXITCODE" }
    $chosen = $json | ConvertFrom-Json
    foreach ($port in $chosen.Ports.PSObject.Properties.Value) {
        if ($ReservedPorts -contains $port) { throw "port $port is reserved for the live site" }
    }
    $chosen
}

function Resolve-BattleServerSource {
    $candidates = @()
    if ($env:DEMO_BATTLE_SERVER_SOURCE) { $candidates += $env:DEMO_BATTLE_SERVER_SOURCE }
    $common = (& git -C $RepoRoot rev-parse --path-format=absolute --git-common-dir) 2>$null
    if ($LASTEXITCODE -eq 0 -and $common) { $candidates += Join-Path (Split-Path $common -Parent) 'battle-server' }
    $candidates += Join-Path $RepoRoot 'battle-server'
    foreach ($candidate in $candidates) {
        if (Test-Path (Join-Path $candidate 'client\caches\pokemon-showdown')) { return (Resolve-Path $candidate).Path }
    }
    throw "no battle-server folder with a built client found (looked at: $($candidates -join '; ')). Set DEMO_BATTLE_SERVER_SOURCE."
}

function Copy-Tree {
    param([string]$From, [string]$To, [string[]]$Exclude = @(), [string[]]$ExcludeFiles = @())
    $threads = [Math]::Max(1, [int][Math]::Floor([Environment]::ProcessorCount * $CpuFraction))
    $arguments = @($From, $To, '/MIR', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', "/MT:$threads")
    if ($Exclude.Count -gt 0) { $arguments += @('/XD') + $Exclude }
    if ($ExcludeFiles.Count -gt 0) { $arguments += @('/XF') + $ExcludeFiles }
    & robocopy @arguments | Out-Null
    if ($LASTEXITCODE -ge $RobocopyFailure) { throw "robocopy $From -> $To failed with exit code $LASTEXITCODE" }
    $global:LASTEXITCODE = 0
}

function Install-Site {
    $source = Resolve-BattleServerSource
    Write-Host "staging the site into $SiteDir (client from $source)"
    if (Test-Path $SiteDir) { Remove-Item $SiteDir -Recurse -Force }
    New-Item -ItemType Directory -Path $SiteDir | Out-Null
    Build-Server
    Update-Web
    $target = Join-Path $SiteDir 'battle-server'
    Copy-Tree (Join-Path $RepoRoot 'battle-server') $target @('node_modules', 'client')
    Copy-Tree (Join-Path $source 'client') (Join-Path $target 'client')
    $modules = Join-Path $source 'node_modules'
    if (Test-Path $modules) { Copy-Tree $modules (Join-Path $target 'node_modules') } else { Invoke-Native 'npm' @('ci', '--no-audit', '--no-fund') $target }
    Set-Content -Path $StagedMarker -Value (Get-Date -Format o)
}

function Build-Server {
    Invoke-Native 'dotnet' @('build', (Join-Path $RepoRoot 'server\DraftLeague.Web.csproj'), '-c', 'Debug', '--nologo', '-o', (Join-Path $SiteDir 'server'))
}

function Update-Web {
    Copy-Tree (Join-Path $RepoRoot 'web') (Join-Path $SiteDir 'web')
}

function Update-BattleServer {
    $target = Join-Path $SiteDir 'battle-server'
    Copy-Tree (Join-Path $RepoRoot 'battle-server') $target @($KeptBattleServerPaths | ForEach-Object { Join-Path $target $_ }) @($KeptBattleServerFiles | ForEach-Object { Join-Path $target $_ })
}

function Read-BotToken {
    $csproj = [xml](Get-Content (Join-Path $RepoRoot 'server\DraftLeague.Web.csproj') -Raw)
    $id = @($csproj.Project.PropertyGroup | ForEach-Object { $_.UserSecretsId } | Where-Object { $_ })[0]
    $file = Join-Path $env:APPDATA "Microsoft\UserSecrets\$id\secrets.json"
    if (-not (Test-Path $file)) { return $null }
    $secrets = Get-Content $file -Raw | ConvertFrom-Json
    $flat = $secrets.PSObject.Properties['Discord:BotToken']
    if ($flat) { return $flat.Value }
    $nested = $secrets.PSObject.Properties['Discord']
    if ($nested -and $nested.Value.PSObject.Properties['BotToken']) { return $nested.Value.BotToken }
    $null
}

function Get-DiscordSetting {
    param($Config, [string]$Name)
    $discord = $Config.PSObject.Properties['Discord']
    if (-not $discord -or -not $discord.Value) { return $null }
    $setting = $discord.Value.PSObject.Properties[$Name]
    if ($setting) { $setting.Value } else { $null }
}

function Get-TestGuildEnvironment {
    param($Config)
    $guildId = Get-DiscordSetting $Config 'GuildId'
    $guildName = Get-DiscordSetting $Config 'GuildName'
    if (-not $guildId -or -not $guildName) { return @{} }
    @{ Discord__TestGuild__Id = [string]$guildId; Discord__TestGuild__Name = [string]$guildName }
}

function Start-Hidden {
    param([string]$Name, [string]$File, [string[]]$Arguments, [string]$WorkingDirectory, [hashtable]$Environment)
    $saved = @{}
    foreach ($key in $Environment.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, [string]$Environment[$key])
    }
    $line = ($Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    $startArguments = @{}
    if ($line) { $startArguments.ArgumentList = $line }
    try {
        Start-Process -FilePath $File @startArguments -WorkingDirectory $WorkingDirectory -WindowStyle Hidden `
            -RedirectStandardOutput (Join-Path $LogDir "$Name.out.log") -RedirectStandardError (Join-Path $LogDir "$Name.err.log") | Out-Null
    } finally {
        foreach ($key in $Environment.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    }
}

function Wait-Healthy {
    param([string]$Name, [scriptblock]$Probe)
    $deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (& $Probe) { Write-Host "$Name is healthy"; return }
        Start-Sleep -Milliseconds $HealthPollMilliseconds
    }
    throw "$Name did not become healthy within $HealthTimeoutSeconds seconds (see $LogDir)"
}

function Test-Port {
    param([int]$Port)
    $client = [Net.Sockets.TcpClient]::new()
    try { $client.ConnectAsync($LoopbackHost, $Port).Wait(500) -and $client.Connected } catch { $false } finally { $client.Dispose() }
}

function Test-Http {
    param([int]$Port)
    try { (Invoke-WebRequest -Uri "http://${LoopbackHost}:$Port/" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200 } catch { $false }
}

function Start-Stack {
    param($Chosen, $Config)
    $ports = $Chosen.Ports
    $dotnetUrl = "http://${LoopbackHost}:$($ports.Dotnet)"
    $clientUrl = "http://${LoopbackHost}:$($ports.Client)"
    $relayBase = "http://${LoopbackHost}:$($ports.Relay)/api/v10/"
    $engine = Join-Path $SiteDir 'battle-server\client\caches\pokemon-showdown'
    Update-Web
    if ((Test-Port $ports.Showdown) -or (Test-Port $ports.Client)) {
        Write-Host 'battle-server code left as staged: a Node server is running (-Stop first to refresh it)'
    } else {
        Update-BattleServer
    }
    $battleServer = Join-Path $SiteDir 'battle-server'
    Set-Content -Path (Join-Path $battleServer '.report-secret') -Value $Chosen.ReportSecret -NoNewline
    $node = (Get-Command node).Source

    if (-not (Test-Port $ports.Relay)) {
        Start-Hidden 'relay' $node @($RelayScript, '--data-root', $DataRoot) $PSScriptRoot @{ DRAFTLEAGUE_DEMO_ROOT = $DataRoot }
    }
    Wait-Healthy 'relay' { Test-Port $ports.Relay }

    if (-not (Test-Http $ports.Dotnet)) {
        Build-Server
        $token = Read-BotToken
        $pickChannel = Get-DiscordSetting $Config 'PickChannelId'
        $environment = @{
            ASPNETCORE_ENVIRONMENT = 'Development'
            ASPNETCORE_URLS = $dotnetUrl
            ConnectionStrings__Default = "Data Source=$(Join-Path $DataRoot 'demo.db')"
            Showdown__ReportSecret = $Chosen.ReportSecret
            History__Root = Join-Path $DataRoot 'seasons'
            Snapshots__Dir = Join-Path $DataRoot 'snapshots'
            Showdown__ClientUrl = $clientUrl
            Teambuilder__TiersRefreshUrl = "$clientUrl/tiers/refresh"
            Cors__Origins__0 = $clientUrl
            Discord__ApiBase = $relayBase
            Discord__ProfileSyncMinutes = $ProfileSyncMinutes
        }
        if ($token -and $pickChannel) {
            $environment.Discord__BotToken = $token
            $environment.Discord__Notify__Enabled = 'true'
            $environment.Discord__Notify__ChannelId = $pickChannel
            $environment.Discord__Notify__SiteUrl = "http://localhost:$($ports.Dotnet)/?as=$($Config.User.DiscordId)"
            $testGuild = Get-TestGuildEnvironment $Config
            foreach ($key in $testGuild.Keys) { $environment[$key] = $testGuild[$key] }
        } else {
            Write-Warning 'the demo sends no Discord messages: it needs Discord:BotToken in the user secrets and Discord.PickChannelId in demo-season.json'
            $environment.Discord__Notify__Enabled = 'false'
        }
        $serverDir = Join-Path $SiteDir 'server'
        Start-Hidden 'dotnet' (Join-Path $serverDir 'DraftLeague.Web.exe') @() $serverDir $environment
    }
    Wait-Healthy 'dotnet' { Test-Http $ports.Dotnet }

    if (-not (Test-Port $ports.Showdown)) {
        Start-Hidden 'showdown' $node @((Join-Path $battleServer 'scripts\showdown.js'), '--data-root', $DataRoot) $battleServer @{
            PORT = $ports.Showdown
            SHOWDOWN_DIR = $engine
            DRAFT_REPORT_URL = "$dotnetUrl/api/showdown/report"
            DRAFT_ROSTER_URL = "$dotnetUrl/api/showdown/roster"
            DRAFT_RANDOM_POOL_URL = "$dotnetUrl/api/showdown/random-pool"
            DRAFT_SEASON_ROSTER_URL = "$dotnetUrl/api/showdown/season-roster"
            DRAFT_BANS_URL = "$dotnetUrl/api/showdown/bans"
        }
    }
    Wait-Healthy 'showdown' { Test-Port $ports.Showdown }

    if (-not (Test-Port $ports.Client)) {
        Start-Hidden 'client' $node @((Join-Path $battleServer 'scripts\serve-client.js'), '--data-root', $DataRoot) $battleServer @{
            PORT = $ports.Client
            BATTLE_PORT = $ports.Showdown
            SHOWDOWN_DIR = $engine
            DRAFT_REPORT_URL = "$dotnetUrl/api/showdown/report"
        }
    }
    Wait-Healthy 'client' { Test-Port $ports.Client }
}

function Register-DetachedRun {
    $name = "$(Get-RootTaskPrefix $DataRoot)$([guid]::NewGuid().ToString('N').Substring(0, $RootKeyLength))"
    $script = "& '$($PSCommandPath -replace "'", "''")' -TaskName $name"
    if ($Restage) { $script += ' -Restage' }
    if ($NoSeason) { $script += ' -NoSeason' }
    $forwarded = $ForwardedVariables |
        Where-Object { [Environment]::GetEnvironmentVariable($_) } |
        ForEach-Object { "`$env:$_ = '$([Environment]::GetEnvironmentVariable($_) -replace "'", "''")'; " }
    $command = (($forwarded -join '') + $script) -replace '"', '\"'
    $arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command `"$command`""
    $action = New-ScheduledTaskAction -Execute (Get-Process -Id $PID).Path -Argument $arguments -WorkingDirectory $PSScriptRoot
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    $principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive
    Register-ScheduledTask -TaskName $name -Action $action -Settings $settings -Principal $principal | Out-Null
    Start-ScheduledTask -TaskName $name
    Write-Host "started detached as scheduled task $name (it removes itself when done); failures go to $DetachedLog"
}

if ($Stop) {
    Stop-Stack
    return
}
if ($Detach) {
    Register-DetachedRun
    return
}

$env:DRAFTLEAGUE_DEMO_ROOT = $DataRoot
New-Item -ItemType Directory -Force -Path $DataRoot, $LogDir | Out-Null
try {
    if (-not (Test-Path $ConfigFile)) { throw "$ConfigFile is missing: it holds the user's Discord id and name" }
    $config = Get-Content $ConfigFile -Raw | ConvertFrom-Json
    if ($Restage) { Stop-Stack }
    if ($Restage -or -not (Test-Path $StagedMarker)) { Install-Site }
    $chosen = Get-FreshPorts
    Start-Stack $chosen $config
    if (-not $NoSeason) {
        if (Test-OwnedProcess 'run.js') {
            Write-Host 'the season driver is already running'
        } else {
            $env:SHOWDOWN_DIR = Join-Path $SiteDir 'battle-server\client\caches\pokemon-showdown'
            Invoke-Native 'node' @($RunScript, '--data-root', $DataRoot) $PSScriptRoot
        }
    }
} catch {
    if ($TaskName) { Add-Content -Path $DetachedLog -Value "$(Get-Date -Format o) $($_ | Out-String)" -Encoding UTF8 }
    throw
} finally {
    if ($TaskName) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue }
}
