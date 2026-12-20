# Pokemon Draft League

A self-hosted platform for running a Pokemon draft league end to end: a snake
draft, a round-robin season, live battles on a private Pokemon Showdown server,
and per-mon stats scraped from every battle replay.

## The three components

```text
server/         ASP.NET Core 9 (net9.0). REST API + SignalR hub + the draft
                engine, and it also serves the web/ folder as static files, so
                the site and the API are same-origin in production. EF Core over
                SQLite (draftleague.db).
web/            Static frontend (plain HTML/CSS/JS, no build step): the draft,
                schedule, playoffs, standings, power rankings, stats, teambuilder and advanced tabs. Loaded by the
                .NET server above.
battle-server/  Node service wrapping a real Pokemon Showdown build (the
                Champions-capable checkout under client/caches, see lib/engine.js):
                a custom-format battle server (:8787) and a static server (:8791)
                that hosts the Showdown client / Teambuilder. Auto-reports every
                finished league game back to the .NET server.
```

Supporting docs: [DEPLOY.md](DEPLOY.md), [AUTH_SETUP.md](AUTH_SETUP.md),
[DATA_MODEL.md](DATA_MODEL.md), and [CLAUDE.md](CLAUDE.md) (the day-to-day
operational notes: dev-server lifecycle, rebuild handshake, cache-busting).

## How it runs in production

Everything is self-hosted on a single Windows box. One .NET process listens on
`localhost:5211` and serves both the web app and the API; the Node battle server
listens on `:8787` and the Showdown client server on `:8791`. A named Cloudflare
tunnel maps them to public subdomains:

| Public URL | Local | Serves |
| --- | --- | --- |
| `dev.loomhozer.ca` / `zst.loomhozer.ca` | `:5211` | web app + REST API (same-origin, no CORS) |
| `zst4.loomhozer.ca` | `:5212` | the ZST 4 archive, shown in place at `zst.loomhozer.ca#ZST 4 Archive` (see [DEPLOY.md](DEPLOY.md)) |
| `showdown.loomhozer.ca` | `:8787` | the Showdown battle server |
| `play.loomhozer.ca` | `:8791` | the self-hosted Showdown client + Teambuilder |
| `loomhozer.ca` / `www.loomhozer.ca` | `:8082` | the personal site (a separate repo, `Desktop\Website`) |

A watchdog, [server/keep-server-up.ps1](server/keep-server-up.ps1), relaunches
any of these (plus `cloudflared`) within a few seconds if it goes down, so the
draft clock and the battle server stay up unattended. The live .NET server runs
a promoted copy at `server/run/DraftLeagueLive.exe`, not the raw build output; a
new build goes live via [server/deploy-run.ps1](server/deploy-run.ps1), and the
watchdog, tunnel config and Node servers via
[server/deploy-live.ps1](server/deploy-live.ps1). See CLAUDE.md for the full
rebuild handshake.

`netlify.toml` and the Netlify path in `web/config.js` are legacy: the site used
to be a static Netlify deploy calling the API cross-origin. It is now served by
the .NET server itself.

## Running it locally

The .NET server serves the web app too, so one process is enough for the core
app:

```powershell
cd server
dotnet run --urls http://localhost:5211
```

On first run it creates `draftleague.db` (SQLite, via `EnsureCreated`, then
[SchemaPatcher](server/Data/SchemaPatcher.cs) adds any table or column a newer
model has that an existing DB lacks, and rebuilds an index the model redefined) and, in
Development, seeds a "Test Season 1" league: the tier rules and the full Pokedex
pool, plus an empty draft. Teams and the snake order are built from whoever is
signed in when an admin presses Start (there is no fixed coach roster). Open
`http://localhost:5211`; served from localhost, `web/config.js` calls the API on
the page's own origin (so an instance on any port talks to itself) and Showdown
at `localhost:8787`.

On the dev machine the whole stack (server, Cloudflare tunnel, both Showdown
servers) is kept alive by `server/keep-server-up.ps1`. `server/start-server.ps1`
boots it: it clears a stale pause flag, starts the watchdog if none is running,
then waits for `:5211` and reports what came up. It runs at boot, before anyone signs
in (the `DraftLeagueBoot` task from `server/install-boot-task.ps1`, so a Windows
Update restart doesn't leave the sites down; it logs on as you with your stored password, never S4U), at logon (hidden, from
`DraftLeagueServerWatchdog.vbs` in the user's Startup folder) and on demand from
the `Start Draft League Server.cmd` desktop shortcut. Running it while the stack
is already up is a no-op, it never starts a second watchdog (one running older
code than `keep-server-up.ps1` is replaced).

For live battles and the Teambuilder, also start the battle server:

```powershell
cd battle-server
npm run showdown        # battle server on :8787
node scripts/serve-client.js   # Showdown client / Teambuilder on :8791
```

An instance with its own client sets `Showdown:ClientUrl`, which the page reads from
`/runtime-config.js` to point the Teambuilder there. `Snapshots:Dir` moves the daily
snapshots (default `Desktop\DraftLeagueSnapshots`).

### Demo season

`tools/demo-season` runs a throwaway eight-coach season against DraftBot's nets on its own
DB, ports and Showdown, under `%LOCALAPPDATA%\DraftLeague\demo-season` (`DRAFTLEAGUE_DEMO_ROOT`):

```powershell
node tools/demo-season/snapshot.js                          # freeze the nets the bots use
powershell -File tools/demo-season/Start.ps1 -Detach        # stage, start, draft and play
powershell -File tools/demo-season/Start.ps1 -Stop          # stop this data root's stack
```

`demo-season.json` in the data root names the user (`User.DiscordId`, `User.Name`) and the
Discord test server (`Discord.GuildId`, `Discord.GuildName`, `Discord.PickChannelId`,
`Discord.MatchChannelId`). The user drafts and plays one regular
match and their first playoff series; the bots draft after a random 1 to 2 s and play the
rest. Discord calls go through a loopback relay that only reaches those channels and the user.
With `GuildId` and `GuildName` set, each start first deletes the bot's own messages in the test
server (see AUTH_SETUP.md); the relay lets those deletes reach only that guild's channels.

### Dev-only endpoints

These are auth bypasses and exist **only in Development**:

| Endpoint | Does |
| --- | --- |
| `POST /dev/token/{discordId}?admin=true&name=Brock&avatar=<https url>` | Mints a bearer token for any id, so the draft can be driven without Discord. Use the `accessToken` as `Authorization: Bearer` |
| `GET /dev/accounts` | Lists seeded/known accounts |
| `POST /dev/drafts/{id}/expire?teamId=` | Forces a coach's pick clock (every clock without `teamId`) to expire, triggering auto-pick |
| `POST /dev/simulate-season` / `POST /dev/simulate-random-season` | Seeds and plays a full test season (real Showdown battles), then scrapes stats from the replays. Set the `DRAFTLEAGUE_BATTLE_SCRIPT` setting (or env var) to a Node script path to use another battler with the same stdin/stdout contract as `battle-server/scripts/simulate-season.js` |
| `POST /dev/play-out-season` | Battles every unplayed regular-season game, then the playoffs, keeping the league's teams, rosters and results. Also honours the `DRAFTLEAGUE_BATTLE_SCRIPT` setting |
| `POST /dev/sync-pokedex` | Re-syncs the Pokedex profiles and mon list from the source sheet |
| `POST /dev/snapshot-now` | Takes a season snapshot immediately |

Starting, rolling back, and other admin actions are real authenticated routes
under `/api/admin/...` requiring the `admin` role.

> Verify without disrupting the running dev server by driving a throwaway
> instance on a spare port with its own DB, never the live `:5211`. See CLAUDE.md.

## The draft

A coach picks a **tier**, not a specific Pokemon. The server offers a random
sample from that tier's remaining pool and the coach chooses one of those. Tiers
are per-league rows (`TierRule`), not constants, so a league can run its own
format without a code change. The seeded format:

| Tier | Options offered | Slots per team |
| --- | --- | --- |
| S | 3 | 1 |
| A | 4 | 2 |
| B | 5 | 3 |
| C | 7 | 4 |

Load-bearing rules, all covered by the test suite:

- **Two coaches draft at once.** The next two turns in the snake are in play, each
  with its own clock. Each holds a saved set in every tier it owes, disjoint from the
  other's, so a roll can never offer or lose a mon to the other coach. At the snake
  turn-around one coach holds both turns and plays them one after the other.
  Below the clocks, "Up next" lists the next five coaches due, skipped turns and
  full rosters accounted for.
- **Options are saved per turn.** Re-requesting returns the same set, so a coach
  cannot refresh until the sample contains something they like.
- **One tier per turn.** Opening C then trying S is rejected.
- **A mon a coach passes over leaves their later rolls.** Every option offered but
  not taken, by a pick or a skip, stays out of that coach's rolls for the draft.
  Only that exact entry: passing Latias still leaves Mega Latias. Passed mons only
  return to fill a roll once too few others are left.
- **Auto-pick walks C then B then A then S.** An idle coach loses their least
  valuable slot, never their S pick.
- **Pick order is shuffled at Start** and the whole draft serializes on a lock,
  so a coach's pick can't interleave with the timer's auto-pick.
- **A single background clock** ([DraftClock](server/Services/DraftClock.cs))
  compares each draft's persisted deadline to the wall clock, so it survives a
  restart and doesn't scale threads with leagues.
- **Rollback returns the Pokemon to the pool** and restores the pick number and
  clock.

## The reroll

After the draft, an admin opens a reroll round (Reroll tab). The top 8 of the
standings each choose one of their mons to replace, see a sample from that mon's
tier's remaining pool, and either take an option in its place or reject and keep
their team. The sample skips any form of a species the team holds or of anything a
team mon evolves from (Goodra bars Sliggoo-H and Goomy). An open offer and a taken mon are held from other
coaches; what a coach passes on goes back to the pool. Decisions are hidden until
all 8 are in, then the swaps apply together: the Reroll tab reveals every reroll
and rejection, and only then do the Tier list, Teams tab and Scrims roster
change hands. A coach's own Teambuilder picker shows their swap once they accept
(the link carries a per-round key); battles keep the applied roster until then.
The admin can finish early (undecided coaches reject) or abort
(every swap undone; refused once a rerolled mon has played). An abort keeps every
roll, with its offers and the coach's own decision, and the next start brings them back, so a
coach can't roll twice. A replaced pick is
kept with `ReplacedAt` set: it drops off the active roster but stays on the Teams
tab, dimmed, with the stats it earned. Engine:
[RerollEngine](server/Services/RerollEngine.cs).

## The season, battles, and stats

Once a draft finishes the server lays down a round-robin schedule
([ScheduleApi](server/Api/ScheduleApi.cs)): a full single round-robin, byes for
odd rosters, one game per pair. It is laid down when the draft starts so the Schedule
tab shows it, then re-anchored when the draft completes: week 1 is due Sunday 23:59 UTC
of the week starting the first Monday after the draft finished, each later week seven
days on (skipped once any result is in). Coaches build their teams in the Teambuilder tab
(the official Showdown client pointed at our custom `gen9championsnatdexzstseason4`
format) and battle on the private server. That format's validator
(`battle-server/showdown-config/custom-formats.js`) enforces the draft per coach:
keyed by the logged-in Showdown name, it fetches the coach's roster from
`/api/showdown/roster/{user}` at validation time and requires every mon to be
drafted, form-changing items (mega stones, the origin orbs, Rusted Sword/Shield) to
unlock only a battle forme the coach drafted, and C-tier picks to Terastallize to
their drafted Tera type. That Tera type is decided at draft time, so nobody picks it:
the validator STAMPS it onto every C-tier set (`applyDraftedTera`) and the teambuilder
does the same as you build (`battle-server/lib/roster-tera.js`), because a set that
arrives without one would otherwise fall back to the species' primary type and be
rejected (Aerodactyl drafted Tera Flying validating as Tera Rock). Scrims
(`gen9championsnatdexscrims`) let any mon Terastallize to the type its coach chose,
except a C-tier pick, which is stamped with its drafted type from
`/api/showdown/season-roster`. Opening the Teambuilder seeds a blank team per matchup into a
folder named for the current season. A drafted mon with a Teams-tab nickname is listed by
it in the Pokemon search (species in italics under it), and adding it to a league team names
the set after it unless the coach already named it.

Random ZST (`gen9championsnatdexrandomzst`) is a doubles practice format with
server-built teams ([random-zst-teams.js](battle-server/showdown-config/random-zst-teams.js)):
each side gets 6 Pokemon, all 12 different species, drawn from every mon ever drafted
(`/api/showdown/random-pool`), at most 1 S, 2 A, 3 B and 4 C per side. A mon's tier is
the one from the most recent season it was drafted in. Its set comes from the stored
[team pastes](DATA_MODEL.md#team-pastes), nickname included, so a drafted mon nobody has a paste for is left out. Only C-tier mons
may Terastallize (never megas or Shedinja, flagged `teraBarred` in the pool), and there is no Sleep Clause.
Each set also carries who brought it and when, shown as "<trainer> S<season> W<week>" (a playoff game: "<trainer> S<season> <round>") in italics
under the name in that player's own mon tooltips: a set brought in several weeks shows one of them,
picked at random each battle, and a set tied to no game shows nothing. The label rides only
in the player's own `|request|`, so the opponent, spectators and the replay never see it.

A forme a mon changes into mid-battle through a signature
move (Keldeo-Resolute via Secret Sword) counts as the same pick as its base, so
drafting one lets a coach bring either; so does a forme you get by choosing the
base's signature ability in the teambuilder (Greninja + Battle Bond is
Greninja-Bond, Rockruff + Own Tempo is Rockruff-Dusk). Battle Bond is the Gen 9
version: +1 Attack, Sp. Atk and Speed the first time the holder KOes something, no
Ash-Greninja form change. A whole type-item family is one pick too (Silvally + any
memory, Genesect + any drive, Arceus + any plate): stats and abilities are the
base's, so a drafted Silvally may be brought as any of its 17 formes. Item formes
that restat or change ability stay separate picks (Giratina-Origin, Necrozma-Ultra,
the Ogerpon masks). A forme that shares a pick plays, scores and gets stats as that pick.

When a battle ends, the Showdown server POSTs its log to
`/api/showdown/report` (shared-secret guarded). The server matches it to the
pending fixture by each side's mons, scores it, updates standings, and folds per-mon
battle stats (KOs, faints, damage dealt/taken, healing, presence, crits, the turn it first
entered) into the Stats tab.
Scrims and Random ZST games are never recorded, by any reporting path.
At team preview it POSTs the log so far to `/api/showdown/started`: when that is the
pending official fixture, recognised the same way, the bot posts the coaches, the week or
playoff round and game, and a watch link in the replays channel, once per fixture.
[ReplayStatsScraper](server/Services/ReplayStatsScraper.cs) parses the log and
attributes every effect to a source: direct hits, delayed attacks (Future Sight,
Doom Desire), entry hazards, status chip, weather, Perish Song, bind moves,
Destiny Bond, recoil and other self-damage, and absorb-ability healing.
A mon disguised by Illusion (Zorua, Zoroark, both regions) is credited as itself from
the turn it enters: our Showdown server replays each finished battle and marks the mon
behind every disguised switch-in (`|zstillusion|` lines, kept out of the served replay),
and for any other log [IllusionResolver](server/Services/IllusionResolver.cs) uses the
reveal, or names the mon only when the log leaves no other story.
The replay link (`/api/matches/{id}/replay`) plays the stored log in Showdown's replay
client, served from our pinned checkout under `/ps/*`
([ShowdownAssets](server/Services/ShowdownAssets.cs)), not upstream's CDN.

A finished game stays spoiler-free on the Schedule tab: it renders collapsed, showing
only the week, the two coaches and the replay link, so you can watch the battle before
the score or the scoresheet reaches you. "Show result" opens one (including your own,
which also collapses the moment it finishes), and which games you've opened is kept per
league and viewer in localStorage, so a re-login brings the same cards back open.

**Playoffs.** Once every regular-season game is played, the top 12 by standings are
seeded into a single-elimination bracket ([Playoffs](server/Services/Playoffs.cs)),
padded to 16 so seeds 1-4 get first-round byes. Every matchup is a best-of-three
series. Each game is an ordinary Match, created once the one before it is played and
both teams are known, a week after the round before; it is reported, scored and
scraped like any other, keeping its replay and both teams' pastes, and counts toward
per-mon stats and KO totals but not the win/loss record. A drawn game counts for
neither side, so the series gets another game. Results stand once the next round is
played. Before seeding, the Playoffs tab shows the bracket the current standings
would make. An imported season shows its bracket as played, since it did not follow the
site's seeding, and a forfeit series reads "Default" and scores 0-0. Playoff games share the Schedule tab's reveal set, and "Show all results"
opens every hidden one at once.

**Seasons.** Each season is its own league, and the newest league (by the day it
began) is the current one the whole site runs. An admin's "New season" button starts
the next one ([Seasons](server/Services/Seasons.cs)): a new league with the current
one's tier rules, settings, pool (none of it drafted) and Pokedex tiers, and a fresh draft, refused
while a draft is under way. "Delete season" deletes the season the URL names,
past ones included, once its name is typed back: the database is first
copied to `%LOCALAPPDATA%\DraftLeague\backups`, and it's refused for the only season
or a draft under way. The Stats tab's season filter starts on the URL's season and shows the current season,
any past one, or all of them, each row naming its season; under All, a mon's rows are
added together across coaches and seasons unless the Combine box is unticked. Its
Regular Season and Playoffs boxes choose the games (playoffs start unticked):
`GET /api/stats?season=<id|all>&regular=false&playoffs=false`, each optional, one row
per pick. Each pick also shows whether it was brought into a playoff game, a game of the
final and the final its team won, and its team's regular-season place; a season still open,
or a game whose replay was never stored, shows a dash (or a "+" on a combined total) rather
than a zero. Highest Placement sorts by the best place, then how many seasons it finished in each place from
there down, then the earliest season to reach its best. Its headers after Trainer drag to reorder, and Reset restores every setting. The
Draft Stats tab has the same season choice (`GET /api/draft-stats?season=<id|all>`).
The season is the URL fragment, by name: `zst.loomhozer.ca#ZST 3` (any case, `%20` too).
No fragment, or one naming no season, shows the newest. It drives the Standings, Draft,
Teams, Schedule, Playoffs, Reroll, Tier list and Tier Shifts tabs: a past season's draft shows
read-only, its teams come from `GET /api/teams?season=<id>` and
`GET /api/players/<discordId>/team?season=<id>`, and its pool and tiers from
`GET /api/pool?season=<id>`. Changing the fragment switches season without a reload.

Each tab, team page and playoff series the user opens is a browser history entry, named
in the URL as `?tab=<view>&team=<discordId>&series=<round:index>#<season>` (no fragment
for the newest season), so Back and Forward step between them and a link or reload
opens that view. An old `?season=<id>` link is dropped.

A coach's Team page opens with a banner (custom title and image, defaulting to the coach's
name and Discord avatar) that the coach or an admin edits; it is one per coach across seasons,
and its images live in `<data root>/banners` (see [coach banners](DATA_MODEL.md#coach-banners)).
Each mon on that page can carry a nickname and a custom sprite, edited by the same coach or an
admin, with sprites in `<data root>/sprites` (see [mon nicknames and custom sprites](DATA_MODEL.md#mon-nicknames-and-custom-sprites)).

Any coach name opens that coach's Team page in the season of the view it was clicked in
(for a row spanning seasons, such as All on Stats or Draft Stats, that row's own season).
The Tier Shifts tab lists the mons whose tier rose, dropped, or that were added to or
removed from the pool in the URL's season since the season before (`GET /api/tier-shifts?season=<id>`).
Each Tier list card in that pool carries its own entry as a corner mark (an arrow, or + when added), from the pool row's `shift`.
Rejections come from picks and a coach's own skips; an auto skip (the clock ran out, or
nothing was eligible) adds none.
Put Me In Coach counts a mon's rejections only from seasons it was drafted in, and
under All, Instant picks counts the seasons it was drafted without one.
Drafters ranks every coach by their median time on the clock per pick or skip, timed-out
turns included. A turn starts at its recorded `TurnStartedAt`, or for older drafts at the
previous pick or skip, so each draft's first such turn is left out.
A mon shown across seasons (a combined row, Draft Stats under All) takes its tier from
the newest pool that lists it; one season's row shows the tier the mon has in that season,
which can differ from the slot it was drafted into (`Pick.Tier`, what slot counting,
rerolls and Tera rules use).

**Tiers.** The site owns every mon's tier. The source sheet supplies the mon list and
profiles; its Tier column only seeds a season that has no Pokedex yet. An admin's Tiering
tab edits the URL season's tiers (S A B C, X banned, Z bad, ? untiered), applying at
once to the pool; a mon drafted, picked or on offer this season can't leave S/A/B/C.
A past season is seeded from its own pool if it has no Pokedex and edits like the
current one, but an imported season is never edited. Its Moves / Items view bans or
unbans single moves and items for that season. The Teambuilder gets the current
season's tiers (below).
The Standings tab counts regular-season games only.

**Past seasons.** A season played before the site existed is imported from a folder
of its collected history ([SeasonHistoryImporter](server/Services/SeasonHistoryImporter.cs)):
`<History:Root>/<slug>/season.json` plus the replay files it names. `History:Root`
defaults to `%LOCALAPPDATA%\DraftLeague\seasons`, and the tools in `tools/history/`
build the folders (see `.claude/skills/season-history/SKILL.md`). An admin lists them
with `GET /api/admin/seasons/importable` and builds one with
`POST /api/admin/seasons/import/{slug}`: the pool, the teams, the draft with every
pick, pass and rejected option, the swaps made after it, and every game, scored and
scraped from its replay by the code that handles a live report. A game's declared
result must equal what its replay shows, and one broken rule refuses the whole file
with every problem named. Importing again rebuilds that season alone; the current
season and any season played on the site are never overwritten. An imported season
is final: reporting or removing a result, a draft start, rollback or abort, a reroll
and a snapshot restore all answer 409.

```jsonc
{
  "schema": 1, "slug": "zst-1", "name": "ZST 1",
  "startedAt": "2024-07-06T22:21:25Z",          // the season's place in the order, before the current one
  "weeks": 11,
  "tierRules": [{ "tier": "S", "slotsPerTeam": 1, "optionsOffered": 3 }],
  "pool": [{ "name": "Corviknight", "tier": "A", "dex": 823, "sprite": "corviknight",
             "hp": 98, "atk": 87, "def": 105, "spAtk": 53, "spDef": 85, "speed": 67,
             "type1": "Flying", "type2": "Steel", "ability1": "Pressure", "ability2": "Unnerve", "hiddenAbility": "Mirror Armor" }],
  "teams": [{ "key": "PAL", "name": "Pallet Town", "coachId": "<Discord id>", "coachName": "ash",
              "playoffSeed": 1, "skipsRemaining": 2 }],
  "draft": {
    "slots": ["CER", "PAL", "PAL", "CER"],        // every turn in order, one team key each
    "picks": [{ "number": 1, "team": "CER", "pokemon": "Corviknight", "tier": "A", "teraType": null,
                "madeAt": "2024-07-07T00:13:44Z", "auto": false,
                "passed": [{ "name": "Cinderace", "teraType": null }] }],
    "skips": [{ "team": "PAL", "afterPick": 12, "madeAt": "2024-07-08T01:02:03Z", "auto": false,
                "passed": [{ "name": "Chi-Yu", "teraType": null }] }]
  },
  "swaps": [{ "team": "CER", "dropped": "Tapu Lele", "added": "Urshifu-R", "tier": "S", "teraType": null,
              "at": "2024-10-28T18:09:00Z" }],    // stored as a reroll leaves them; `added` may be another team's mon
  "matches": [{
    "week": 1, "playoffRound": null, "playoffSlot": null,
    "home": "PAL", "away": "CER", "result": "HomeWin", "homeScore": 6, "awayScore": 0,
    "replay": "replays/regular-season/<replay id>.json",   // null records the declared result alone, with no stats
    "playedAt": "2024-07-24T18:00:00Z",           // optional
    "homePlayer": { "id": "<Discord id>", "name": "<Showdown name>" },   // optional: the coach and the log's name otherwise
    "awayPlayer": null
  }]
}
```

**Power rankings.** The Power Rankings tab ranks people, not teams, RPI-style
([PowerRankings](server/Services/PowerRankings.cs)) over the played regular-season
games of every season (`GET /api/power-rankings`): 25% win rate, 50% opponents' win
rate (excluding their games against the player), 25% opponents' opponents' win rate.
Every game records who played it, `Match.HomePlayerId`/`AwayPlayerId` (the coaches'
Discord ids unless someone stood in) with their Showdown names, so a person's seasons
add up under one id. A draw is half a win, a schedule with nothing to average counts
as .500, and ties fall back to the all-time record.

**The Champions mod.** Every league format runs on Pokemon Champions (Regulation
M-B), so megas, including the ones vanilla Showdown never shipped, are native to
the dex, and the league plays that game's mechanics: Stat Points instead of EVs
(66 per mon, 32 per stat), no IVs, level 50, PP capped at 20. Champions turns
Terastallization off; the league restores it (`actions.canTerastallize` in the
format) because C-tier picks are drafted with a Tera type. Champions also CUT
content: ~194 gen-9 moves are "Past" there and learnsets were trimmed (Archaludon
lost Body Press, Garchomp lost Aqua Tail), and whole species were dropped. `NatDex
Mod` plus the two National Dex hooks in the format put all of it back, deferring
legality to the gen-9 National Dex validator, so the league's pool is the full
National Dex with Champions mechanics on top. The npm
`pokemon-showdown` package predates the mod, so the server runs the
Champions-capable Showdown checkout the client build maintains, resolved by
[battle-server/lib/engine.js](battle-server/lib/engine.js). Showdown's gen-5 sprites (its
animated front gif where there is no gen-5 art) are served at `/sprites/pokemon/<slug>` from
`server/sprite-cache/`, which the server fills for the whole pool at startup and revalidates
against Showdown at each one ([SpriteCache.cs](server/Services/SpriteCache.cs)). Icons for megas without
a Showdown sprite fall back through Serebii's Z-A artwork and PokeAPI (see
[web/sprite.js](web/sprite.js)).

Three build-artifact patches keep the vendored client in step, and all must be
re-run after `cd client && node build`:
`scripts/patch-client-tiers.js` writes the league's X/S/A/B/C/Z tiers (from the generated `data/tiers.json`) into the
teambuilder tables and lists the items a ZST format unbans in its item list, and
`scripts/patch-client-tera.js` puts back the Tera Type
control the teambuilder hides for any format whose id says "champions", and
`scripts/patch-client-sprites.js` downloads every Showdown sprite set and the icon
sheet for the megas newer than the pinned client into its `sprites/` folder, with a
manifest `serve-client.js` serves them from (Z-A artwork where Showdown has none).
Every other sprite, the audio and the set files come from Showdown's CDN
(`SHOWDOWN_CDN`): `serve-client.js` points the client's `Dex.resourcePrefix` there and
redirects a missing `/sprites/`, `/audio/` or `/data/sets/` file to it.

The tiers come from the site: `serve-client.js` reads the current season's from
`GET /api/showdown/tiers` into `data/tiers.json` (not committed) on start, every 30
minutes and whenever the site POSTs `/tiers/refresh` after a tier change
(`Teambuilder:TiersRefreshUrl`, blank turns the ping off)
([lib/tier-sync.js](battle-server/lib/tier-sync.js)). It re-runs
`patch-client-tiers.js` whenever they change or a client rebuild left the tables
unpatched, so a newly tiered mon never shows as Illegal.

**Season simulation.** The dev "Simulate season" flow builds fully random teams
(random natures, Stat Point spreads, abilities, moves, items; see
[battle-server/lib/random-team.js](battle-server/lib/random-team.js)), then runs each
one through Showdown's own TeamValidator (the engine behind the Teambuilder's
"Validate" button) and repairs anything illegal, so a synthetic team is legal exactly
where a coach's is. Both the battles and that gate use
`[Gen 9 Champions] NatDex ZST Sim`, which shares the live format's ruleset, banlist,
unbanlist, National Dex hooks and restored Terastallization and drops only the draft-roster
check a headless run has no coach for, so a simulated season plays by the rules real
games do. It then plays a
whole season of real Showdown battles headlessly, playoffs included, and scrapes the
results, so the schedule/standings/stats/playoffs tabs can be exercised without
waiting on live games.

## Auth

Opening the site makes you a **visitor**: the whole league is readable with no
Discord prompt. Becoming a **player** takes an invite link, which an admin copies
from the draft tab. Sign-in itself is Discord OAuth (Authorization Code + PKCE).
Every `/api` route is authenticated and the caller's identity comes from the
token, never the request body. Setup, including the client secret (which must
never be committed to this public repo), is in [AUTH_SETUP.md](AUTH_SETUP.md).

## Tests

Four suites, all runnable offline:

```powershell
cd server.Tests   ; dotnet test        # xUnit: draft engine, scoring, replay scraper, endpoints, watchdog
cd web            ; npm test           # node:test: pool/MVP logic, sprite fallback, teambuilder, auth, the Stats page
cd battle-server  ; npm test           # node:test: team packing, formats, custom megas, sim battles
cd tools/history  ; python -m unittest discover -s tests   # unittest: the past-season tools
```

The replay-scraper attribution rules and the icon-fallback chain in particular
are locked down by dedicated regression tests, so a future change can't silently
mis-credit a KO or leave a mon with a missing icon.
