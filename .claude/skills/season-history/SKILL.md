---
name: season-history
description: Turn one past season of the league (its Google Sheets and the Discord dumps) into the organised season folder the site imports, and import it. Use when asked to pull, organise, verify or re-run the history of a past season, or to add a new past season.
---

# Season history

A past season lives outside the repo, under the data root (`DRAFTLEAGUE_DATA`, else
`%LOCALAPPDATA%\DraftLeague`). `tools/history/paths.py` derives every path, never hardcode one.
Sheet ids, Discord ids, message links and anything said in chat stay in the data root: the repo is public.

```text
<data root>/
  sources.json                   by hand: the server, its channels, each season's sheet ids and windows (see sources.py)
  accounts.json                  by hand: an account someone left, linked to the one they use now, with sources
  players.json                   stage 2: one entry per person across every season
  seasons/<slug>/                slug is zst-1, zst-2, ...
    raw/sheet/                   the public season sheet: signed-in-export.xlsx, tabs/*.csv
    raw/backend-sheet/           its ZSTDB source sheet, same layout
    sheet.json, sheet-notes.md   stage 1: what the sheets say
    season.json                  stage 3: the season as the site imports it
    manifest.json                stage 3: every match, its replay file and where it came from
    gaps.md                      stage 3: everything missing, dead, ambiguous, inferred or ruled on
    replays/regular-season/      stage 3: <replay id>.json, .log, .html
    replays/playoffs/
    replays/remakes/             games replayed or thrown out
    replays/other/               tests and anything else that is not a league game
  discord/raw/<channel>.json     every message of a league channel, oldest first
  discord/raw/members.json       the server's member list
  discord/raw/attachments/       images fetched from messages (brackets, announcements)
  discord/replay-posts.json      stage 2: every replay posted, with its result line
  discord/draft-<slug>.json      stage 2: the draft as the bot ran it
  discord/draft-annotations.json by hand: what a human message in the draft channel meant
  discord/swaps-<slug>.json      by hand: roster changes after the draft
  discord/timeline.json          by hand: dates, playoff series and rulings, each with its message link
  replays/cache/                 every replay downloaded once: <id>.json, .log, .html, _index.json
  pastes/cache/                  every pokepaste downloaded once: <id>.json
  pastes/screenshots/            #pastes screenshots transcribed: <message id>.txt
  pastes/pastes.json, report.md  every team paste kept, the games each was used in, and the gaps
  backups/                       a copy of the live database taken before each import
```

## Tools (`tools/history/`), in the order they run

- `sheet_export.mjs <sheet id> <out.xlsx>`: xlsx export through the signed-in Chrome on CDP port 9333.
- `dump_tabs.py <xlsx> <tabs dir>`: every tab to `<tab>.values.csv` (cached values), `.formulas.csv` (cell, formula),
  `.links.csv` (cell, url), plus `_index.json` (tabs, tables, merged cells). Needs `openpyxl`.
- `sheet_<slug with _>.py`: stage 1, one script per season because every sheet is laid out differently. Reads through
  `tabs.py` (`Book(season, 'sheet' | 'backend-sheet')` with `values`, `formulas`, `links`, `source`).
- `discord_dump.py`: channel and member dumps through the site's bot (`Discord:BotToken` user secret), for the
  server and channels in `sources.json`. Never a user account.
- `discord_attachments.py <channel id> <message id>...`: the attachments of those messages.
- `replays_download.py`: every replay URL found in the sheets and dumps, into `replays/cache/`.
- `discord_replays.py`: `replay-posts.json` and `replay-posts-notes.md`.
- `discord_drafts.py`: `draft-<slug>.json` for every season with a draft window, and a check of each roster.
- `check_swaps.py <slug>`: the hand-kept swaps against the rosters each playoff replay shows.
- `players.py`: `players.json`.
- `assemble.py`: stage 3 for every season with a `sheet.json` (or the slugs given), built by `season_sources.py`
  (the sources and the pool), `season_draft.py` (picks, skips, turn order) and `season_matches.py` (games, replays).
- `pastes_download.py`: every pokepaste linked in `#pastes`, `#match-results` and the sheets, into `pastes/cache/`.
- `pastes_match.py <database.db>`: `pastes/pastes.json` and `pastes/report.md` (see Team pastes).
- `check_stats.py <database.db> <slug>...`: after an import, the site's per-mon games, kills and deaths against the
  sheet's own scrape.

Scripts are Python 3 standard library only (bar `openpyxl` in `dump_tabs.py`), 4-space indents, no comments
unless the code cannot be understood without one, British spelling, no magic numbers, no em dashes.
Raw data is never edited. Every script can be re-run and overwrites only its own output; a re-run with
unchanged sources writes the same files. Console output on this machine is cp1252: scripts that print message
text call `sys.stdout.reconfigure(encoding='utf-8')` first. No script touches the data root when imported, so
`python -m unittest discover -s tests` (run in `tools/history`) tests them against a throwaway root; every fix
to a tool lands with a test there.

## Stage 1: `sheet.json`, one season's sheets

Prefer the backend sheet (plain values) and use the public sheet for what only it holds (schedule layout,
playoffs bracket, standings). Where both hold a fact, compare them and record a gap on any difference.

Every fact carries a `source` (`Book.source`) so it can be traced to a cell. Names are copied exactly as
the sheet spells them; no identity or species normalisation happens in this stage.

```jsonc
{
  "schema": 1,
  "slug": "zst-1",
  "name": "ZST 1",
  "weeks": 11,
  "tierRules": [{ "tier": "S", "slotsPerTeam": 1, "optionsOffered": 3 }],
  "teams": [{
    "trainer": "Ash", "team": "Pallet Town", "abbreviation": "PAL", "colour": "#32527B", "quote": "...",
    "otherNames": ["ash k"],          // every other spelling of this trainer found in this season's tabs
    "source": {}
  }],
  "pool": [{                          // the season's tier list: every draftable mon, drafted or not
    "name": "Corviknight", "tier": "A", "dex": 823, "showdownName": "Corviknight", "spriteId": "corviknight",
    "type1": "Flying", "type2": "Steel", "hp": 98, "atk": 87, "def": 105, "spa": 53, "spd": 85, "spe": 67,
    "abilities": ["Pressure", "Unnerve", "Mirror Armor"]
  }],
  "draft": {
    "events": [                       // every row of the draft log, in sheet order
      { "kind": "pick", "number": 1, "trainer": "Misty", "tier": "A", "pokemon": "Corviknight",
        "teraType": null,
        "offered": [{ "name": "Cinderace", "teraType": null }],   // every option shown that turn, the pick included
        "source": {} },
      { "kind": "pass", "number": 13, "trainer": "Brock", "tier": "S",
        "offered": [{ "name": "Chi-Yu", "teraType": null }], "source": {} }
    ],
    "notes": []                       // how the draft ran, as far as the sheets show
  },
  "rosters": [{ "trainer": "Ash", "pokemon": [{ "name": "Archaludon", "tier": "A", "teraType": null }] }],
  "transactions": [{ "kind": "trade", "week": 4, "detail": "...", "source": {} }],
  "matches": [{
    "stage": "regular", "week": 1,
    "home": "PAL", "away": "CER",     // team abbreviations, in the sheet's own left/right order
    "homeScore": 6, "awayScore": 0,   // null when the sheet has no score
    "replays": [{ "url": "https://replay.pokemonshowdown.com/...", "source": {} }],
    "source": {}
  }, {
    "stage": "playoff", "round": 1, "roundName": "Quarters", "slot": 1, "game": 1,
    "home": "PEW", "away": "CER", "homeScore": 0, "awayScore": 1, "replays": [], "source": {}
  }],
  "pastes": [{ "trainer": "Misty", "week": 1, "url": "https://pokepast.es/...", "source": {} }],
  "standings": [{ "abbreviation": "PAL", "wins": 9, "losses": 2, "kills": 59, "deaths": 27, "diff": 32, "rank": 1 }],
  "playoffs": { "teams": 8, "bestOf": 3, "seeds": [{ "seed": 1, "abbreviation": "PAL" }], "notes": [] },
  "sheetGameStats": [{                // the sheet's own per-mon scrape of each game, to check the site's scraper against
    "replayUrl": "https://replay.pokemonshowdown.com/...", "week": 1, "pokemon": "M-Banette", "nickname": "...",
    "kills": 4, "deaths": 0, "wins": 1, "losses": 0, "damageDealt": 1055, "damageTaken": 265,
    "hpRecovered": 0, "hpHealed": 0, "crits": 1, "source": {}
  }],
  "gaps": [{ "kind": "missing-replay", "detail": "Week 9 PAL v CER has no Scrapes link", "source": {} }]
}
```

Rules:

- A draft row whose tier ends in `*` (or has no Pokemon) is a `pass`: the options were shown and none was taken.
  Keep the tier without the `*`.
- The Scrapes tab lists one block of rows per game: the replay link sits on the block's first row, and the block
  runs to the next link. Attach every row to its game. A game with rows but no link, or a link that is not a
  replay URL, is a gap.
- Map each Scrapes game to its Results/Schedule match through the week and the two rosters (each row's Pokemon
  belongs to one drafted roster). A match with no game, or a game with no match, is a gap.
- Anything the tabs record that this contract has no field for (bans, captains, free agency, rule notes,
  trades, hall of fame, MVPs) goes under a top-level `"extra": {}` key with its source, and is named in the report.
- Check the result before reporting: every team has a full roster under the tier rules, every week has
  teams/2 matches, wins and losses recomputed from `matches` equal `standings`, every `matches[].replays[].url`
  is unique, and every Pokemon named in the draft, rosters and game stats exists in `pool`. Each failed check
  is either fixed in the script or recorded in `gaps`.

The report back is short: the counts (teams, pool, picks, passes, matches by stage, replays, pastes, game-stat
rows), every gap, and every place the sheet was ambiguous and what was assumed.

## Stage 2: Discord

`discord/replay-posts.json`, one entry per replay id:

```jsonc
{
  "id": "gen9natdex6v6doublesdraft-2166817974",
  "season": "zst-1",                                 // by the earliest post, against sources.json postsFrom
  "posts": [{ "channel": "replays", "messageId": "...", "messageUrl": "...", "postedAt": "...", "authorId": "...",
              "author": "...", "live": false, "text": "the message, trimmed" }],
  "result": { "leftId": "100000000000000001", "leftScore": 4, "rightScore": 0, "rightId": "...",
              "messageId": "...", "raw": "Result: || <@...> 4-0 <@...>||" },
  "context": ["Week 2", "Quarterfinals game 1"]     // labels found in the same or neighbouring messages
}
```

`discord/draft-<slug>.json`: the draft as the draft bot ran it in `#drafting`, inside the season's draft window.
People are Discord ids here. A human message the script cannot read on its own (a mistaken skip, an option
replaced by hand) is explained in `draft-annotations.json`, keyed by message id.

```jsonc
{
  "slug": "zst-1", "bot": "Random Draft Bot", "startedAt": "...", "endedAt": "...",
  "participants": ["100000000000000001"],          // as the bot confirmed them
  "order": ["100000000000000002"],                 // the first round's order, as the bot announced it
  "events": [                                       // every turn, in order
    { "kind": "pick", "number": 1, "userId": "100000000000000002", "tier": "A", "pokemon": "Corviknight",
      "teraType": null, "offered": [{ "name": "Cinderace", "teraType": null }],
      "offeredAt": "...", "pickedAt": "...", "messageIds": ["...", "..."] },
    { "kind": "pass", "userId": "...", "tier": "S", "offered": [], "at": "...", "messageIds": [] },
    { "kind": "auto", "userId": "...", "detail": "what the bot said", "at": "...", "messageIds": [] }
  ],
  "rosters": { "100000000000000001": [{ "pokemon": "Corviknight", "tier": "A", "teraType": null }] },
  "after": [{ "at": "...", "authorId": "...", "text": "...", "messageId": "..." }],   // rerolls, trades, swaps, fixes posted after the draft
  "gaps": []
}
```

`discord/swaps-<slug>.json` (by hand from the sheets and the channels, then `check_swaps.py`): every roster change
after the draft. Before the playoffs each playoff team could replace drafted mons (the redraft in ZST 1, the Rip
Zone in ZST 2, the ranch in ZST 3).

```jsonc
{
  "slug": "zst-1", "name": "redraft", "rules": ["one swap per tier", "offers include eliminated teams' mons"],
  "swaps": [{
    "userId": "100000000000000003", "team": "CER", "tier": "S", "dropped": "Tapu Lele", "added": "Urshifu-R",
    "teraType": null, "fromTeam": "PEW",             // the eliminated team the mon was taken from, else null
    "offered": [{ "name": "Palafin", "teraType": null, "fromTeam": null }],
    "at": "2024-10-28T18:09:00Z", "source": "<message link or sheet cell>", "certainty": "confirmed"
  }],
  "declined": [{ "userId": "...", "team": "...", "tier": "A", "source": "..." }],
  "gaps": []
}
```

`discord/timeline.json` (by hand from `#announcements`, `#match-results`, `#scheduling` and `#game-spoilers`, every
fact with its message link): per season the draft dates, week deadlines, the end of the regular season, the
playoff format and seeds, each playoff series as announced, the champion, and every ruling that changes a result
(forfeits, remakes, replays that do not count, coach changes, trades, free agency).

`players.json`: a person is one Discord account. A season's coach is the account whose drafted roster equals a
sheet team's; a Showdown name belongs to whoever played the most games under it, and a game it played on someone
else's roster is listed under `review` as a stand-in. Two accounts are one person only through `accounts.json`,
on evidence the entry cites. A person split in two splits their stats and their Power Rankings record on the site.

## Stage 3: assembly and import

`assemble.py` writes `season.json` (the format is in `README.md`), `manifest.json`, `gaps.md` and the `replays/`
folders. Its rules:

- A mon's name is the newest season's name for that sprite, so one mon is one row across seasons.
- A mega or Shedinja never has a Tera type (`DraftEngine.TeraBarred`), whatever the bot assigned.
- A regular-season match nobody played, or one abandoned or forfeited over a bad setup, is left out. A playoff
  forfeit is kept: a series decided without a game is one row with a result, no scores and no stats.
- A match's replay is the sheet's link; where that is missing or dead, the replay both coaches posted in Discord.
  A replay that did not count goes to `remakes/` or `other/` and is never imported.
- Every difference between the sources, every inference and every ruling is written to `gaps.md`.

Import on a copy before the live site, and back the live database up first (`sqlite3 .backup` into `backups/`):

```bash
cd server && dotnet build DraftLeague.Web.csproj
ASPNETCORE_ENVIRONMENT=Development ConnectionStrings__Default="Data Source=verify.db" \
  ./bin/Debug/net9.0/DraftLeague.Web.exe --urls http://localhost:5199 &
curl -s -X POST -H "Authorization: Bearer <admin token>" http://localhost:5199/api/admin/seasons/import/zst-1
python tools/history/check_stats.py server/verify.db zst-1
```

The import replaces only its own season and can be run again. It refuses the whole file, naming every problem,
when a replay's outcome disagrees with the declared result or a mon is not in the pool.

## Team pastes

Every pokepaste posted in `#pastes` is a paste, plus any that only `#match-results` or a sheet names. A team posted
as a `#pastes` screenshot is one once transcribed by hand to `pastes/screenshots/<message id>.txt` (a Showdown
export; `discord_attachments.py` saves the image). The same team posted twice is two pastes. `pastes_match.py` reads a copy of the database, never writes it, and links each game
side to the paste of the six its replay shows (a mon's form or mega counts as the mon):

- `team`: the coach's own posting, or anyone's within 48 hours of the game, nearest first; one game per posting.
- `results` / `sheet`: the paste the `#match-results` row or the sheet gives that game, preferred over time.
- `again`: the same six posted again beside a game that already has one.
- `reused`: a side still empty takes its coach's earlier posting of the same six.
- `time`: a game with no replay takes the coach's one posting from 12 hours before to 72 after it that fits the
  roster, and none when there are several.

A paste is discarded (listed with why, never stored) when it was never fetched, holds fewer than six sets, or
was replaced by the same person within an hour by the same team or by the one a game used. `report.md` lists every
side with no paste and why, every discard, every paste no game used, and every link over 24 hours from its game.

Import on the copy first, as above, then on live once approved: `POST /api/admin/pastes/import`. It links a
paste to a match by season, week, playoff slot and coaches, so a season import re-links that season by itself.
