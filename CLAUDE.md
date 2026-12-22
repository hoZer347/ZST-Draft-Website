# Draft League: project notes

- No em dashes anywhere (UI copy, comments, commit messages, prose): use a comma, parentheses, a colon or two sentences.
- README.md, DEPLOY.md, AUTH_SETUP.md and DATA_MODEL.md stay accurate and succinct, each fact once: when a change makes one wrong, fix it in the same turn. This file holds operational habits, not user-facing docs.
- Bump `?v=NN` on every asset in `web/index.html` after editing web files, or browsers serve stale CSS/JS.

## Dev server (:5211)

- The .NET API and web app run at http://localhost:5211; the Cloudflare tunnels `dev.loomhozer.ca` / `zst.loomhozer.ca` point there; `web/config.js` is same-origin locally.
- The watchdog `server/keep-server-up.ps1` relaunches it and cloudflared within about 5s of going down, the Showdown servers within about 20s.
- After any change, restart the server and leave it up; never end a turn with :5211 down. Health check: `curl -s -o /dev/null -w "%{http_code}" http://localhost:5211/` (expect `200`).
- Live runs `server/run/DraftLeagueLive.exe`, a renamed copy, not the build output (`bin/Debug/net9.0`), so a `dotnet build` does not go live on its own. The process is `DraftLeagueLive`, never `DraftLeague.Web`.
- To promote a build: `dotnet build` in `server/`, then `powershell -File server/deploy-run.ps1` (sets `.server-paused`, kills live, robocopies to `run/`, re-creates the exe, clears the flag; the watchdog relaunches).
- Nothing may log on as the owner by itself (that wrecks their cached passwords): no boot task, no stored password, no S4U. The stack starts only at sign-in, and the watchdog unregisters a leftover `DraftLeagueBoot`.
- A watchdog in another session than your shell's denies the kill, so the script hands the deploy to the `DraftLeagueSession` task. A stack in your own session is killed directly. Don't kill live by hand.
- Never leave `server/.server-paused` behind (it silently keeps the server down); if :5211 is off, delete any stale one first.
- Config or appsettings-only changes still need `deploy-run.ps1` (config lives in `run/` too) but no rebuild.
- Never recreate the DB: it holds the live season. New tables and columns are added by `server/Data/SchemaPatcher.cs`.
- Past seasons are pulled, organised and imported with the [season-history](.claude/skills/season-history/SKILL.md) skill. Their sheet ids, Discord ids and chat stay in the data root, never in this public repo.

## Battle servers

- The Node servers in `battle-server/` load their code once at start: the Showdown battle server (`scripts/showdown.js`, :8787) and the client static server (`scripts/serve-client.js`, :8791, the Teambuilder at `play.loomhozer.ca` / `127.0.0.1:8791`).
- After editing any `battle-server/scripts/*.js` or a lib it requires, restart it: `powershell -File server/restart-node.ps1 8791` (or `8787`, or `8791,8787`). It kills the process for the watchdog to relaunch, handing off to `DraftLeagueSession` like `deploy-run.ps1` only when the watchdog is in another session than the shell.
- Confirm a client-server edit landed: `curl -s http://127.0.0.1:8791/teambuilder | grep <new-token>`.

## A server fix is done only once it is live

- A fix to the watchdog, the tunnel config or the Node servers is done only after `powershell -ExecutionPolicy Bypass -File server/deploy-live.ps1` exits 0 and the fix has been seen working on the live site. A green test or a commit proves nothing about the running processes.
- The script restarts what is stale, compares each process's start stamp and code hash in `server/.live` with the disk, and holds sockets through the tunnel for five minutes. It refuses to restart the tunnel or :8787 during a live battle unless given `-Force`.
- Before calling an old failure current, check the dated lines in `server/keep-server-up.log`.

## The Showdown engine lives in the client cache

- The league's formats need the `champions` mod, which the npm `pokemon-showdown` package doesn't ship, so `battle-server/lib/engine.js` resolves the engine to `battle-server/client/caches/pokemon-showdown` (the checkout the client build clones and compiles). Everything in `battle-server/` requires Showdown through it, never by package name. `SHOWDOWN_DIR` overrides the choice.
- Stop :8787 before rebuilding the client: the rebuild git-pulls and recompiles the directory the server runs out of.
- After a `cd client && node build`, re-run `node scripts/patch-client-tiers.js` (league tiers, which `serve-client.js` also re-applies on start and whenever the site's tiers change), `node scripts/patch-client-tera.js` (the Tera Type control, which the teambuilder hides for any format whose id contains "champions") and `node scripts/patch-client-sprites.js` (the new megas' sprites and the icon sheet, also re-run when upstream redraws a mega).
- The patch scripts are load-bearing: `serve-client.js` rewrites the shell so every script and stylesheet we have on disk is served from our copy instead of hotlinked from play.pokemonshowdown.com (`lib/client-shell.js`). Upstream's CDN is their live deploy and drifts from our pinned client: a newer `data/graphics.js` threw `eHTML is not defined` inside `new Battle()` so no battle room opened, and their CSS dropped the `.select.teamselect` rules our team buttons rely on.
- `serve-client.js` also rewrites `js/oldclient/client-mainmenu.js` at serve time (format dropdown default and the remembered last format, `lib/client-format-default.js`); it logs an error and serves the stock file if a client update changes the code it patches.
- The shell also gets `lib/client-origin-tooltip.js`, which wraps `BattleTooltips.prototype.showPokemonTooltip` to add the Random ZST origin line; it logs an error in the browser console if a client update drops that method.

## Verify on an isolated instance, never live :5211

Hitting :5211 mutates real dev data (starts drafts, reseeds the DB). Test ad-hoc endpoints against a throwaway with its own DB:

```bash
cd server && dotnet build DraftLeague.Web.csproj
ASPNETCORE_ENVIRONMENT=Development ConnectionStrings__Default="Data Source=verify.db" \
  ./bin/Debug/net9.0/DraftLeague.Web.exe --urls http://localhost:5199 &
```

- Running the exe directly tests your latest code without promoting it live.
- Dev auth: `POST /dev/token/<discordId>?admin=true`, use the `accessToken` as a Bearer. A fresh `verify.db` seeds a NotStarted draft.
- Tear down by its `--urls` (not by port, since Windows' TCP table omits listeners), then `rm -f verify.db*`:
  `Get-CimInstance Win32_Process -Filter "Name='DraftLeague.Web.exe'" | Where-Object CommandLine -like '*localhost:5199*' | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }`

## Tier-coloured Pokemon entries (`.tier-fill` / `.tier-entry`)

Every drafted-mon element (Standings, Draft Stats, the draft pick feed, the schedule's battle-stats rows) reuses one standard in `web/style.css`:

- `.tier-fill`: the colouring only, display-agnostic (a tier lip and a 90deg wash). Compose `tier-fill tier--X [tier-fill--mine]`.
- `.tier-entry`: `.tier-fill` plus a flex sprite/name/value row for simple lists. Compose `tier-entry tier--X [tier-entry--mine]`. It reads `--entry-sprite` (default 34px): set it on the caller and row and sprite scale together.
- `tier--S/A/B/C` set `--tc` from the `--tier-*` root vars (omit for a neutral row). `*-mine` adds the Poke-red accent ring for the signed-in coach's own mon, from `myTeamId` (draft, schedule) or `data.myTeamId` (scoreboard).
- Exceptions: the Stats table re-implements the look per cell (`.stats-row--mine`), because box-shadow on a `<tr>` is unreliable with sticky columns; Standings rows are coloured by rank (`.opgb-0..3`, `.standings-row--mine`), not tier.

```js
const mine = myTeamId != null && p.teamId === myTeamId;
li.className = `pick tier-fill tier--${p.tier}${mine ? ' tier-fill--mine' : ''}`;
li.className = `leader-row tier-entry${e.tier ? ` tier--${e.tier}` : ''}${mine ? ' tier-entry--mine' : ''}`;
```
