# Deploying

The whole stack is self-hosted on one Windows box and exposed through a single
named Cloudflare tunnel. There is no cloud host; "deploy" means "promote a build on
that box and keep the processes up."

## What runs, and where it's exposed

| Process | Local | Public (Cloudflare tunnel `loom-tunnel`) |
| --- | --- | --- |
| .NET server (web app + API + SignalR) | `:5211` | `dev.loomhozer.ca`, `zst.loomhozer.ca` |
| ZST 4 archive (the `ZST-4` branch, `Desktop\ZST 4`) | `:5212` | `zst4.loomhozer.ca` |
| Showdown battle server (`battle-server`) | `:8787` | `showdown.loomhozer.ca` |
| Showdown client / Teambuilder | `:8791` | `play.loomhozer.ca` |
| pay-page (unrelated project, `C:\Users\3hoze\pay-page`) | `:8080` | `justfuckingpayme.com`, `www.justfuckingpayme.com` |
| personal site (unrelated project, `C:\Users\3hoze\Desktop\Website`) | `:8082` | `loomhozer.ca`, `www.loomhozer.ca` |

The .NET server serves the web page and the API on the same origin, so production
calls are relative (`/api/...`) with no CORS. `web/config.js` selects the API and
Showdown targets by hostname (localhost, `*.loomhozer.ca`, else legacy).

## Keeping it up

`server/keep-server-up.ps1` is the watchdog, launched at boot (before sign-in) by the
`DraftLeagueBoot` scheduled task (install with `server/install-boot-task.ps1`) and at
sign-in from the user Startup folder. The boot task logs on as the owner with a stored password, never
S4U (an S4U logon at boot locks the owner out of their DPAPI secrets, losing every saved login); after a
password change re-run `server/install-boot-task.ps1`. The watchdog re-enables the boot task if it is
found disabled, but disables an S4U one and warns.
Every ~5s it relaunches anything down: the .NET server, `cloudflared`, both Node
servers, the pay-page server on :8080 and the personal-site server on :8082. It never kills a live
process: a Node server that stops answering is logged and left running, and is relaunched
once it has exited. Each Showdown launch writes `server/showdown-logs/<start time>.out.log`
and `.err.log`, and the newest 40 files are kept. `restart-node.ps1` clears a hung :8787 or :8791; a hung :8080 or :8082
needs killing by hand. Three failed connects in a row count as down. Ports are checked by connecting, because Windows' TCP table has omitted live
listeners since 2026-10-30. It also enforces an always-awake power
profile so the draft clock keeps firing while unattended. Manage it by its
`.watchdog.pid` / `.watchdog.alive` files, never by matching command lines (a match
would kill the watchdog itself).

After editing the watchdog, run `server/deploy-live.ps1`: it starts the task that owns
the running stack (`stack-task.ps1`) and `start-server.ps1` replaces a watchdog whose
stamp in `server/.live` no longer matches its code. That task is `DraftLeagueBoot` when the
watchdog runs in session 0, else `DraftLeagueSession`, which registers itself unelevated on
first use and runs `start-server.ps1` in your session, since a process a shell spawns dies
with the shell's job object.

Relaunch it by hand with the script path quoted, or the space in "Pokemon Draft League"
splits the argument and PowerShell exits immediately (silently leaving nothing
supervised):

```powershell
$s = 'C:\Users\3hoze\Desktop\Pokemon Draft League\server\keep-server-up.ps1'
Start-Process powershell -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$s`"" -WindowStyle Hidden
```

Tunnel config lives in `%USERPROFILE%\.cloudflared\config.yml`. It sets `protocol: http2`,
because QUIC connections dropped about every four minutes on this box and took live
sockets with them, and logs to `cloudflared.log` beside it.

## Promoting a new build

The live server runs `server/run/DraftLeagueLive.exe`, a renamed copy, not the build
output. A build does not go live on its own:

```powershell
cd server
dotnet build
powershell -File deploy-run.ps1   # pauses + kills live, copies bin/Debug/net9.0 to run/, re-creates the exe, unpauses
```

The watchdog relaunches from `run/` within ~5s. When the boot task started the stack it
runs in session 0, where a normal shell can't kill it, so `deploy-run.ps1` drops a
`.deploy-requested` flag and starts `DraftLeagueBoot`, whose `start-server.ps1` runs the
deploy there. `restart-node.ps1 <port>` restarts the Node servers (:8787, :8791) the same
way, through a `.node-restart-requested` flag. Config/appsettings-only changes still
need `deploy-run.ps1` (config lives in `run/` too) but no `dotnet build`. See CLAUDE.md
for the full handshake and the `.server-paused` caveat.

### The ZST 4 archive

`zst.loomhozer.ca#ZST 4 Archive` shows Season 4 as it ran: the page sees the fragment and fills
the window with an iframe of `zst4.loomhozer.ca` (`archives` in `web/config.js`). That is
the `ZST-4` branch checked out in `Desktop\ZST 4`, beside this repo
([archive-site.ps1](server/archive-site.ps1)), running `run\DraftLeagueArchive.exe` on
:5212 with its own copy of the Season 4 Final database. Its `battle-server\client` is a
junction to this repo's. The watchdog keeps it up once that exe exists. Promote an
archive build with `deploy-run.ps1 -Archive`, which pauses only the archive
(`.archive-paused`). The branch turns its daily snapshots off (`Snapshots:Daily`), since
they would overwrite the live league's under the same names.

`deploy-live.ps1` takes the watchdog, `config.yml` and the Node servers live. The watchdog
stamps each launch in `server/.live` with its pid, start time and code hash. The script
restarts what no longer matches the disk, fails if anything stays stale, then holds sockets
through the tunnel for five minutes and fails on a closed socket or a relaunch. A live
battle stops it before any restart, unless `-Force` is given, and it counts them with
`/livebattles` from `live-battles.js`. A stamp follows the process the watchdog launched, so
an old orphan that still holds :8787 passes beside a new launch that never bound.

## Secrets

Never commit secrets; this is a public repo. Supply out of band (see AUTH_SETUP.md):
`Discord:ClientId`, `Discord:ClientSecret`, and `Jwt:Key` via user-secrets in dev, or
environment variables (`Discord__ClientSecret`, double underscore) in production.
Production refuses to start without a real `Jwt:Key`; Development generates a throwaway
one per run.

## Legacy

`server/Dockerfile`, `server/fly.toml`, `netlify.toml`, and the `netlify.app` entries
still in `appsettings.json` / `web/config.js` are from an earlier Fly.io + Netlify plan
that was never used. They're inert. The tunnel setup above replaced them.
