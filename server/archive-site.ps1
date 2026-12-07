# The ZST 4 archive: the ZST-4 branch checked out in its own folder beside this
# repo, run with its own copy of the Season 4 Final database. The web app shows it
# in place at zst.loomhozer.ca#ZST 4 Archive (web/nav-logic.js); the tunnel serves it
# at zst4.loomhozer.ca. Dot-sourced by keep-server-up.ps1, deploy-run.ps1 and
# deploy-live.ps1.
$archiveName    = 'ZST 4'
$archivePort    = 5212
$archiveProcess = 'DraftLeagueArchive'
$archiveRoot    = Join-Path (Split-Path (Split-Path $PSScriptRoot)) $archiveName
$archiveServer  = Join-Path $archiveRoot 'server'
$archiveExe     = Join-Path $archiveServer "run\$archiveProcess.exe"
$archivePause   = Join-Path $PSScriptRoot '.archive-paused'

function Start-Archive {
    Start-Process -FilePath $archiveExe -ArgumentList '--urls', "http://localhost:$archivePort" `
        -WorkingDirectory $archiveServer -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $archiveServer 'server.out.log') `
        -RedirectStandardError  (Join-Path $archiveServer 'server.err.log')
}
