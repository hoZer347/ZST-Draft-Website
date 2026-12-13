# Data model & draft process

The database is the single source of truth. The server engine owns every mutation
under one lock; clients only render state and post intents.

## Layers

| Layer | Does | Where |
| --- | --- | --- |
| Web client | Renders, posts tier/pick/start intents, listens for live updates | [web/](web/) |
| API | Authenticated HTTP, thin over the engine | [server/Api/](server/Api/) |
| Engine | All draft mutations, serialized under one lock | [server/Services/DraftEngine.cs](server/Services/DraftEngine.cs) |
| Clock | Background service; auto-picks when a deadline passes | [server/Services/DraftClock.cs](server/Services/DraftClock.cs) |
| Hub | SignalR push of turn/pick/state changes | [server/Hubs/DraftHub.cs](server/Hubs/DraftHub.cs) |
| DB | EF Core + SQLite | [server/Data/](server/Data/) |

## Entities

```mermaid
erDiagram
    User ||--o{ RefreshToken : has
    User ||--o{ Team : "coaches (by DiscordId)"
    User ||--o| CoachBanner : "banner (by DiscordId)"
    Pick ||--o| PickCustom : "nickname and sprite"
    League ||--o{ Team : has
    League ||--o{ PokemonEntry : "pool"
    League ||--o{ PokedexEntry : "pokedex"
    League ||--o{ LeagueBan : "move/item bans"
    League ||--o{ TierRule : "format"
    League ||--|| Draft : "one per league"
    Draft ||--o{ DraftSlot : "pick order"
    Draft ||--o{ OfferedOption : "turns in play"
    Draft ||--o{ Pick : "history"
    Draft ||--o{ PassedOption : "passed per coach"
    Team ||--o{ Pick : makes
    PokemonEntry ||--o{ Pick : drafted
    Team ||--o{ PokemonEntry : "drafted (DraftedByTeamId)"
    League ||--o| Reroll : "one per league"
    Reroll ||--o{ RerollEntry : "top 8"
    RerollEntry ||--o{ RerollOption : offered
```

- **User**: one row per Discord account. `DiscordId` (the snowflake) is the
  system-wide identity (`Team.CoachId`, `DeviceRegistration.UserId`,
  `NotificationRecord.UserId` all hold it). `Username`/`AvatarHash` are display-only, set at sign-in and refreshed from Discord by `DiscordProfileSync`; a new username also renames the coach's teams (`Name`, `CoachName`) in seasons that aren't imported. `AvatarHash` is a Discord hash, null (Discord's default avatar is shown), or a full `https://` URL (used as is; set by `/dev/token?name=&avatar=`).
  `IsAdmin` gates start/abort/rollback. **RefreshToken**: long-lived, hashed.
- **League**: one season, with its own `Pool`, `Teams`, `TierRules`, one `Draft`.
  The newest by `CreatedAt` (then `Id`) is the current season; older leagues are history
  (`GET /api/seasons`, `POST /api/admin/seasons` starts the next,
  `DELETE /api/admin/seasons/{id}?confirm=<name>` deletes one and all its rows). `Imported` marks a
  season built from collected history (README, Past seasons): its `CreatedAt` is the
  day its draft began, and nothing may change it afterwards. `Simulated` marks one filled by
  a dev season simulator.
  `PickTimerSeconds` (default 300) is the per-pick clock.
- **TierRule**: per-tier format, unique per `(LeagueId, Tier)`. `SlotsPerTeam` (how
  many of this tier a team drafts) and `OptionsOffered` (how many random options a
  coach is shown). Seeded format below.
- **PokedexEntry**: one mon of a season's Pokedex, whatever its tier, unique per
  `(LeagueId, Name)`. `Tier` is `S/A/B/C/X/Z/Untiered` (X banned, Z bad); the admin Tiering
  tab edits it for the URL's season, never an imported one. The sheet supplies the profile and the mon
  list, never the tier after the first sync. The pool is materialised from the S/A/B/C rows.
  A new season copies the Pokedex, tiers included. Profile fields live on `PokemonProfile`,
  shared with `PokemonEntry`.
- **LeagueBan**: one season's override of a move's or item's default legality, unique per
  `(LeagueId, Kind, ShowdownId)`. `Kind` is `move` or `item`, `ShowdownId` the engine id,
  `Banned` the season's state. Only entries that differ from the format's default (built by
  `battle-server/scripts/ban-catalog.js`) are stored; the admin Tiering tab's "Moves / Items" view edits
  them for the URL's season, never an imported one. A new season copies them; the battle server
  and teambuilder read the current season's through `/api/showdown/bans`.
- **PokemonEntry**: one draftable mon, S/A/B/C only. `Tier` (S/A/B/C) is the mon's tier in
  that season, shown in every season view; `DexNumber`, `Sprite` (the
  Showdown slug, e.g. `charizard-megay`, distinguishing forms that share a dex;
  every season takes the newest pokédex's slug for a mon of the same name at boot, sheet
  sync and import, so a slug fixed in the sheet reaches past seasons).
  `DraftedByTeamId` is `null` while available and set once drafted, **this is how a
  mon leaves the pool.** Pool imported into
  [server/Data/pokemon-pool.json](server/Data/pokemon-pool.json) and loaded by
  [DevSeed](server/Data/DevSeed.cs).
- **Draft**: `State` (`NotStarted → Running → Complete`, plus `Paused`), `Order` (the
  flat snake sequence of `DraftSlot`s), `CurrentIndex` (the first open position),
  `Offered` (the saved sets of the turns in play), `Picks` (history).
- **DraftSlot**: one position, `Position` + `TeamId`. Built at Start (round *r* forward
  on even rounds, reversed on odd). `Done` once its turn ended. `Held` while it is one
  of the next two open positions, the turns in play. A held slot runs its own clock
  (`TurnStartedAt`, `PickDeadline`), except a coach's second held turn at the snake
  turn-around, which waits with no clock until their first ends. A pick or `DraftSkip`
  keeps the turn's `TurnStartedAt` and `Position`.
- **OfferedOption**: one mon saved for a held turn (`Position`, `TeamId`), in every tier
  that coach still owes, so the two turns in play never share a mon (unique per draft).
  `Revealed` once the coach opens that tier. Deleted when the turn ends; the unpicked
  mons go back to the pool.
- **PassedOption**: a pool entry a coach was offered and didn't take (`TeamId`,
  `PokemonEntryId`, and `PickId` when passed over by a pick, null when by a skip).
  Kept out of that coach's later rolls by exact entry, so other forms with the same
  dex number stay in. Goes with its pick on rollback; cleared on abort; carried in snapshots.
- **Pick**: authoritative record, `PickNumber`, `TeamId`, `PokemonEntryId`, `Tier` (the slot
  it was drafted into, which slot counting, rerolls and Tera use; it can differ from the
  mon's current `PokemonEntry.Tier`),
  `WasAutoPick`, `MadeAt`. `WasReroll` marks a pick a reroll added; `ReplacedAt` is
  set on the pick it replaced, which then leaves the active roster. A mon has at most
  one active pick (`PokemonEntryId` is unique among picks with no `ReplacedAt`), so
  one a team gave up can be picked again.
- **Reroll**: the post-draft round, `State` (`NotStarted → Running → Complete`). An
  abort returns it to `NotStarted`, keeping each entry that has a `DroppedPick`.
  **RerollEntry**: one per seeded team, `Seed`, the locked `DroppedPick` and its
  `Tier`, `Decision` (`Pending`, `Accepted`, `Rejected`), `NewPick`. **RerollOption**: a
  mon offered to that entry, its rolled `TeraType`, and whether it was `Chosen`.

Seeded format:

| Tier | SlotsPerTeam | OptionsOffered |
| --- | --- | --- |
| S | 1 | 3 |
| A | 2 | 4 |
| B | 3 | 5 |
| C | 4 | 7 |

So each team drafts **S A A B B B C C C C**, 10 mons over 10 snake rounds.

## The draft process

```mermaid
stateDiagram-v2
    [*] --> NotStarted
    NotStarted --> Running : admin Start
    Running --> Running : offer / pick / auto-pick / rollback
    Running --> Complete : last slot filled
    Running --> NotStarted : admin Abort
    Complete --> NotStarted : admin Abort
```

1. **Seed** (dev only): create the league, tier rules, and pool, plus an **empty**
   draft. No teams or order are seeded.
2. **Authenticate**: Discord OAuth (PKCE), or in Development mint a token with
   `POST /dev/token/{discordId}?admin=true`. Each real sign-in becomes a participant.
3. **Start** (admin, `POST /api/admin/drafts/{id}/start`): gathers every signed-in
   user (the reserved `admin` excluded), gives each a Team if they lack one, builds the
   snake `Order`, sets `Running`, puts the first two turns in play and saves their sets.
   Re-starting after an abort rebuilds the roster.
4. **Offer** (a coach in play, `POST /api/drafts/{id}/offer`): reveals that coach's saved
   set for the tier, up to `OptionsOffered` mons eligible for them, leaving out ones that
   coach passed over (`PassedOption`) unless too few others remain. A tier with too few
   mons left is split between the two turns, the odd one to the earlier. Re-opening
   returns the same set. A tier with no open slot for that team is rejected.
5. **Pick** (`POST /api/drafts/{id}/pick`): only from the coach's revealed set. Writes the
   `Pick` (numbered in the order picks land), stamps `DraftedByTeamId`, ends the turn,
   releases the rest of its set and puts the next open position in play, pushing
   `pickMade`/`turnChanged`. Once every roster is full the draft is `Complete`.
6. **Auto-pick**: on a missed `PickDeadline`, [DraftClock](server/Services/DraftClock.cs)
   skips or fills that coach's least valuable open slot (walks C→B→A→S) from their own
   saved set and marks `WasAutoPick`. The other turn's clock is untouched.
7. **Rollback** (`POST /api/drafts/{id}/rollback`): returns the last mon to the pool and
   puts that turn back in play, ahead of the later one. Allowed for an admin **or** the coach who made it.
   Blocked while a reroll exists, kept rolls included: only a draft abort clears those.
8. **Abort** (admin, `POST /api/admin/drafts/{id}/abort`): undoes every pick, restores
   the pool, clears the clock and the reroll, returns to `NotStarted`.
9. **Refresh the pool** (admin, `POST /api/admin/drafts/{id}/sync-pokedex`): re-pulls
   the Pokedex profiles and mon list from the source sheet and rebuilds the pool from the
   Pokedex without starting anything. Readied players, teams and draft state are untouched.
   `NotStarted` only, since a re-sync deletes undrafted mons the sheet no longer lists.

All mutations serialize on one process-wide lock, so two coaches' picks and the clock's
auto-pick can never both burn the same turn or take the same mon.

## Draft API + live updates

| Method | Route | Who |
| --- | --- | --- |
| GET | `/api/drafts` , `/api/drafts/{id}` | any signed-in |
| POST | `/api/drafts/{id}/offer` , `/pick` , `/skip` | a coach whose turn is in play |
| POST | `/api/drafts/{id}/rollback` | admin or last picker |
| POST | `/api/admin/drafts/{id}/start` , `/abort` | admin |
| POST | `/api/admin/drafts/{id}/sync-pokedex` | admin, `NotStarted` only |
| GET | `/api/leagues/{id}/reroll` | any signed-in |
| POST | `/api/leagues/{id}/reroll/offer` , `/accept` , `/reject` | seeded coach |
| POST | `/api/admin/leagues/{id}/reroll/start` , `/finish` , `/abort` | admin |

Live updates arrive on the `/hubs/draft` SignalR hub (`turnChanged`, `pickMade`,
`optionsOffered`, `pickSkipped`, `pickRolledBack`, `draftStateChanged`,
`rerollChanged`); the client re-reads `GET /api/drafts/{id}` on each and falls
back to 5s polling if the socket drops. Its `upNext` lists the team ids of the next
five turns after the two in play, in pick order, leaving out turns a coach no longer
owes (`DraftEngine.TurnsAhead`).

## Beyond the draft

Once a draft completes, the season adds more entities and endpoints (see
[server/Api/ScheduleApi.cs](server/Api/ScheduleApi.cs)): a **Match** per round-robin
fixture, per-mon **PokemonStat** aggregates (every game), and stored replay logs.
Start Turn Average is `StartTurnTotal` (the turn a mon first entered, a lead
being 1) over `StartTurnGames` (the games it entered), so it sums across seasons.
A pick's playoff honours aren't stored: [PokemonHonours](server/Services/PokemonHonours.cs)
reads them from the bracket, `PlayoffStat` and the final's replays, and the place from the
regular-season standings, leaving null whatever a season can't settle yet.
A played Match keeps who played it: `HomePlayerId`/`AwayPlayerId` (Discord ids, the
two coaches unless someone stood in) and `HomePlayerName`/`AwayPlayerName` (the
Showdown names on the log). `Match.LiveBattleRoom` is the Showdown room of the latest
official battle playing it and `LiveBattleStartedAt` when the first one started, set by
`/api/showdown/started` and used for the Discord start announcement.
**PlayoffStat** holds the same counters for playoff games alone and
`Team.PlayoffBattleTurns` the playoff share of `BattleTurns`, so stats without
playoffs are the total less that share, and playoffs alone are that share. Playoffs add
`Team.PlayoffSeed` (frozen once the regular season is complete) and
`Match.PlayoffRound`/`PlayoffSlot` (null for regular-season games; a best-of-three
series is the slot's games in Id order; an imported season's slots are as played, and a
forfeited series is one decided game with no scores), see
[server/Services/Playoffs.cs](server/Services/Playoffs.cs). Battles are
auto-reported from the Showdown server to `/api/showdown/report`, scored, and scraped
into stats by [ReplayStatsScraper](server/Services/ReplayStatsScraper.cs). See the
README for that pipeline.

## Discord reminders

`DiscordReminders` holds one row per message the bot owes a coach: unique `Key` (what it is
about, e.g. `pick:{draftId}:{position}:{turnStart}`, `match:{matchId}:{teamId}`,
`saturday:{matchId}:{teamId}`), `LeagueId`, `UserId` (Discord id), `Kind` (PickUp,
MatchUpcoming, MatchSaturday, MatchStart), `Content`, `CreatedAt`, `SentAt`, `Attempts`, `NextAttemptAt`
and `FailureReason` (set on a permanent failure, retries exhausted, or "no longer due").
[DiscordReminders](server/Services/DiscordReminders.cs) queues and sends them from the plan
in [DiscordReminderPlanner](server/Services/DiscordReminderPlanner.cs); see AUTH_SETUP.md.

## Coach banners

`CoachBanners` holds the custom banner on a coach's Team page: `CoachId` (Discord id, the
key), `Title` (at most 60 characters, null for the coach name) and `ImageFile` (null for the
Discord avatar). One row per coach, shown in every season, and kept apart from `User` and
`Team` so the Discord sync never touches it. A row with neither field set is deleted.
Uploads are PNG, JPEG or WebP up to 5 MB, 16 to 8000 pixels a side and 40 million pixels;
the stored file is always our own WebP re-encode at the source resolution (orientation applied,
metadata dropped, lossless for PNG and lossless WebP, quality 95 for JPEG and lossy WebP) at
`<data root>/banners/<32 hex>.webp`, and a new name on every replace.
See [UploadedImages](server/Services/UploadedImages.cs) and [BannersApi](server/Api/BannersApi.cs).

| Method | Route | Who |
| --- | --- | --- |
| PUT | `/api/players/{discordId}/banner/title` | that coach or an admin |
| PUT | `/api/players/{discordId}/banner/image` | that coach or an admin; 413 over 5 MB, 415 for other formats |
| DELETE | `/api/players/{discordId}/banner/image` | that coach or an admin |
| GET | `/api/banners/{file}` | anyone (image tags send no token) |

## Mon nicknames and custom sprites

`PickCustoms` holds a nickname and a custom sprite for one pick (a drafted mon on one team
in one season, so past seasons can be named too): `PickId` (the key, cascade-deletes with the
`Pick`), `Nickname` (at most 18 characters, Showdown's own limit) and `SpriteFile`. A row with
neither field set is deleted. Sprite uploads follow the banner rules and are stored at
`<data root>/sprites/<32 hex>.webp`; the card draws them smoothly, stock sprites pixelated.
The team payload carries `pickId`, `nickname` and `customSprite` on each mon, and `/api/showdown/roster/{user}` carries
the `nickname` the teambuilder names a set after when the coach adds that mon to a league team.
Files left by deleted picks (draft reset, rollback) and by failed writes are swept at startup
from both the `banners` and `sprites` folders when no row references them and they are over an
hour old.
See [PickCustomsApi](server/Api/PickCustomsApi.cs) and [StoredImages](server/Services/StoredImages.cs).

| Method | Route | Who |
| --- | --- | --- |
| PUT | `/api/picks/{pickId}/nickname` | the pick's team coach or an admin; 400 over 18 characters |
| PUT | `/api/picks/{pickId}/sprite` | the pick's team coach or an admin; 413 over 5 MB, 415 for other formats |
| DELETE | `/api/picks/{pickId}/sprite` | the pick's team coach or an admin |
| GET | `/api/sprites/{file}` | anyone |

## Team pastes

Every team export a coach used, kept per season ([TeamPasteStore](server/Services/TeamPasteStore.cs)):

- **TeamPaste**: one export, with its `Source` (`Discord`, `Sheet`, `MatchResults`, or
  `Battle` for the teams a recorded match was played with), a unique `SourceKey`, the
  coach (`CoachId`, `CoachName`), who posted it and when (`AuthorId`, `AuthorName`,
  `PostedAt`), `Url` (none for a transcribed screenshot), `Title`, `Label`, `MessageUrl` and the verbatim `Export`.
- **TeamPasteSet**: one mon of the export, parsed: `Slot`, `Species`, `SpeciesId` (a
  leading Mega/Primal becomes the suffix form, `slowbromega`), `BaseSpeciesId` (no form
  or mega), item, ability, Tera type, nature, EVs, IVs, level, moves and its `Text`.
- **TeamPasteGame**: the pastes brought to a match side (`home`/`away`), `How` it was
  tied (`Team`, `Results`, `Sheet`, `Again`, `Reused`, `Time`, `Battle`); unique per
  paste, match and side. Deleting a match drops its links, not the paste.

The collected pastes come from `<data root>/pastes/pastes.json` (written by
`tools/history/pastes_match.py`; the data root is the parent of `History:Root`). An
import upserts each paste by key, deletes collected pastes the file no longer lists, and
links each game to its match by season, week, playoff round and slot, both coaches and
the game's position among those matches. It also re-runs after a snapshot restore and a
history import. Battle pastes (`battle:<matchId>:<side>`) follow the matches' exports and
are synced on every recorded report and season reset.

| Method | Route | Who |
| --- | --- | --- |
| POST | `/api/admin/pastes/import` | admin; 404 without the file, 400 on bad JSON or schema |
| GET | `/api/pastes?season=&coach=&species=&matchId=&source=` | any signed-in |

`season` is a league name or id, `coach` a Discord id, `species` matches any set's
species or base species.

## Frontend layout conventions

- **No page-level horizontal scrollbar at any width.** The root clips horizontal
  overflow (`html { overflow-x: hidden }`); anything genuinely wider (the stats table)
  scrolls inside its own `overflow-x: auto` box.
- **Full-bleed views** (`.layout`, `.stats-view`, `#view-teambuilder`) break out of
  `main`'s centered column with `width: 100vw` + `margin-left: calc(50% - 50vw)`.
  `100vw` counts the scrollbar gutter, so without the root clip they'd overflow a few
  px and add a permanent bottom scrollbar.
- **The tier list fits by design**: `.tl-grid` is `repeat(auto-fill, minmax(116px, 1fr))`.
  Change the `116px` minimum to reflow density, never add scroll.
- Prefer bounded, scoped scroll (`.sched-scroll` caps its own height) over pushing the
  page wider or taller.
