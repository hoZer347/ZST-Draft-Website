# Moving the live battle server to upstream Pokemon Showdown master

Deployed 12 Dec 2026: server `24c80eefd`, client `e6e9bf8`, both `origin/master` (from server
`00c061991`, client `085dfab`). The server and client must move together:
the new server text layout (`data/text`, `{TRAINER1}` placeholders) is read by the client build, and
the old client throws `BattleText[atk]` undefined (the `origin-tooltip` test) against it.

Run from the League repo root after this branch (`upstream-showdown`) is merged there, with nothing
live mid-battle. Everything below is PowerShell and derives its paths from the repo root.

## What changed in the repo

- `battle-server/showdown-config/custom-formats.js`: `NATDEX_HOOKS` removed (upstream `natdexmod`
  now carries `onChangeSet`, `checkCanLearn` and `onValidateSet`), and the `ohkoclause` entry in
  `CLAUSE_BANS` removed (upstream's OHKO Clause now has its own banlist). The Z-Move Clause
  expansion stays, it still bans by a hook.
- `battle-server/test/league-bans.test.js`: matches the above (baxcalibrite is a real item now).
- `battle-server/patches/showdown-battle-perf.patch`: the `sim/battle.ts` effect callback-name cache.
  It was never tracked, so the old cache only had it as a dirty file. The deploy re-applies it from here.
- `battle-server/scripts/check-heatran-mega.js`: the post-deploy check (Heatran-Mega team validates
  on `gen9championsnatdexzstsim`).
- `lib/engine.js`, `scripts/showdown.js`, the chat plugins and the three `patch-client-*` scripts
  needed no change: they run unmodified against upstream and the full suite passes.

## Why the cache must be re-checked-out first

- The live cache and client were checked out with `core.autocrlf=true`, so every file is CRLF. The new
  client's translation build parses `translations/en-template.ts` with a `$`-anchored regex and fails on
  CRLF ("maps to missing region"). Set `core.autocrlf=false` and re-checkout both before pulling.
- `build-indexes` runs `git pull` in the cache, so both checkouts must be on branch `master`, clean
  apart from the perf patch.
- The client's `play.pokemonshowdown.com/config/{config.js,config-test.js,coil.json,colors.json}` are
  hand-made copies of the upstream symlinks (the live `config.js` points the client at
  `showdown.loomhozer.ca`). They are overwritten by the re-checkout, so they are saved and restored.
- Every node process of the ZST 4 archive shares this client through a junction. Check nothing of it
  runs against the cache before starting (step 2).

## Steps

```powershell
$ErrorActionPreference = 'Stop'
$repo    = (Resolve-Path .).Path
$battle  = Join-Path $repo 'battle-server'
$client  = Join-Path $battle 'client'
$ps      = Join-Path $client 'caches\pokemon-showdown'
$perf    = Join-Path $battle 'patches\showdown-battle-perf.patch'
$cfgDir  = Join-Path $client 'play.pokemonshowdown.com\config'
$cfgKeep = Join-Path $env:TEMP 'pdl-client-config'
$cfgFiles = 'config.js', 'config-test.js', 'coil.json', 'colors.json'

# 1. No live battle.
if ((& node (Join-Path $battle 'scripts\live-probe.js') battles) -ne '0') { throw 'A battle is live.' }

# 2. Stop the watchdog (it relaunches :8787 within 20s) and the two Node servers. :5211 stays up.
#    Anything else running out of the cache (the archive's node) must be listed and stopped too.
Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object { $_.CommandLine -like '*pokemon-showdown*' -or $_.CommandLine -like '*serve-client*' -or $_.CommandLine -like '*showdown.js*' } | Select-Object ProcessId, CommandLine
Stop-Process -Id ([int](Get-Content (Join-Path $repo 'server\.watchdog.pid'))) -Force
foreach ($port in 8787, 8791) {
    Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | ForEach-Object { Stop-Process -Id $_.OwningProcess -Force }
}
# the showdown child of :8787 is started with cwd = the cache; confirm nothing is left:
Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object { $_.CommandLine -like '*pokemon-showdown*' }

# 3. Server cache to origin/master, perf patch re-applied.
git -C $ps config core.autocrlf false
git -C $ps checkout master
git -C $ps checkout -- .
git -C $ps pull --ff-only
git -C $ps apply $perf
git -C $ps log --oneline -1                      # expect 24c80eefd (or newer)

# 4. Client to origin/master, local config kept.
New-Item -ItemType Directory -Force $cfgKeep | Out-Null
foreach ($f in $cfgFiles) { Copy-Item (Join-Path $cfgDir $f) $cfgKeep -Force }
git -C $client config core.autocrlf false
git -C $client checkout master
git -C $client checkout -- .
git -C $client pull --ff-only
foreach ($f in $cfgFiles) { Copy-Item (Join-Path $cfgKeep $f) $cfgDir -Force }
Push-Location $client
npm install
node build full                                   # git pull is a no-op now; npm run build compiles the patched cache
if ($LASTEXITCODE -ne 0) { throw 'client build failed' }
Pop-Location

# 5. The league's client patches.
Push-Location $battle
node scripts\patch-client-tiers.js
node scripts\patch-client-tera.js
node scripts\patch-client-sprites.js
if ($LASTEXITCODE -ne 0) { throw 'a patch-client script failed' }

# 6. Before anything goes live: the Heatran-Mega check, and the suite.
#    (engineDir installs custom-formats.js and the Random ZST files into the cache's dist.)
node scripts\check-heatran-mega.js                # expect "Heatran-Mega exists: true" and "team valid", exit 0
if ($LASTEXITCODE -ne 0) { throw 'Heatran-Mega does not validate on gen9championsnatdexzstsim' }
npm test                                          # expect 320 pass, 0 fail
if ($LASTEXITCODE -ne 0) { throw 'battle-server tests failed' }
Pop-Location

# 7. Bring the stack back and prove it. The watchdog was stopped, so start it through its task.
. (Join-Path $repo 'server\stack-task.ps1')
Start-StackTask 120
powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'server\deploy-live.ps1')
```

Step 6 `npm test` needs the cache's `config/config.js` to hold the dev flags (`noipchecks`,
`noguestsecurity`, `nothrottle`) and `users.js` to carry the same-name merge. `scripts/showdown.js`
applies them on every start, and the step 3 re-checkout wipes them, so the two `lone-join` tests fail
with "no login" until step 7 has started the server once. Run `npm test` again after step 7.

## Verify on the live site

- `curl -s http://127.0.0.1:8791/teambuilder` returns 200, and a Champions format's teambuilder lists
  Heatran-Mega (the `patch-client-tiers` step wrote its tier into `teambuilder-tables.js`).
- Validate a `gen9championsnatdexzstsim` team with Heatran-Mega on `showdown.loomhozer.ca` (team
  validate in the teambuilder, or `node battle-server/scripts/check-heatran-mega.js`, which uses the
  live cache directly).
- Watch `server/keep-server-up.log` for the first relaunches, and `server/.live` for fresh 8787 and
  8791 stamps. `deploy-live.ps1` exits 0 only if all stamps match the disk and the five minute socket
  hold passes.

## Rolling back

The old state is `git -C $ps checkout 00c061991`, `git -C $client checkout 085dfab`, the old
`custom-formats.js` from the repo history, `node build full` and the three patch scripts, then step 7.
The live cache dir has no other copy, so before step 3 take one if there is room:
`robocopy $client "$client.bak" /MIR /XD node_modules`.
