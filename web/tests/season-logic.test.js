'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const {
  CURRENT_SEASON, ALL_SEASONS, DEFAULT_STATS_FILTER, seasonOptions, seasonForName, seasonNameOf, draftForSeason, poolPath, tierShiftsPath, bansPath, banPath, pokedexPath, pokedexEntryPath, seasonLeagueId, teamsPath, teamPath, statsPath, draftStatsPath,
  seasonOfLeague, rowSeason, statsKey, anyGames, combineByPokemon, seasonLabel, seasonSortValue, startTurnAverage,
  ordinal, honourText, unsettledNote, placeText, comparePlacement,
} = require('../season-logic.js');

const games = (season, regular, playoffs) => ({ season, regular, playoffs });

// Shaped like GET /api/seasons: newest first, the newest flagged current.
const seasons = [
  { id: 3, name: 'ZST 6', current: true },
  { id: 2, name: 'ZST 5', current: false },
  { id: 1, name: 'ZST 4', current: false },
];

test('options run current, then each past season newest first, then All', () => {
  assert.deepEqual(seasonOptions(seasons), [
    { value: CURRENT_SEASON, label: 'Current (ZST 6)' },
    { value: '2', label: 'ZST 5' },
    { value: '1', label: 'ZST 4' },
    { value: ALL_SEASONS, label: 'All' },
  ]);
});

test('a season name picks that season, the current one by its own selection', () => {
  assert.deepEqual(seasonForName('ZST 5', seasons), { season: '2', name: 'ZST 5' });
  assert.deepEqual(seasonForName('ZST 6', seasons), { season: CURRENT_SEASON, name: 'ZST 6' });
});

test('season names match in any case and with stray spaces, spelt back as the season spells them', () => {
  assert.deepEqual(seasonForName(' zst 4 ', seasons), { season: '1', name: 'ZST 4' });
});

test('no name, or one no season has, is the current season with no name', () => {
  for (const name of [null, undefined, '', 'ZST 9', 'ZST', 'ZST 4 Archive'])
    assert.deepEqual(seasonForName(name, seasons), { season: CURRENT_SEASON, name: null });
  assert.deepEqual(seasonForName('ZST 5', null), { season: CURRENT_SEASON, name: null });
});

test('a selection names its season, or null when unknown', () => {
  assert.equal(seasonNameOf(CURRENT_SEASON, seasons), 'ZST 6');
  assert.equal(seasonNameOf('1', seasons), 'ZST 4');
  assert.equal(seasonNameOf('9', seasons), null);
  assert.equal(seasonNameOf('1', null), null);
});

test('a single season offers only Current and All', () => {
  assert.deepEqual(seasonOptions([{ id: 1, name: 'ZST 4', current: true }]).map((o) => o.label),
    ['Current (ZST 4)', 'All']);
});

test('no seasons still offers All', () => {
  assert.deepEqual(seasonOptions([]), [{ value: ALL_SEASONS, label: 'All' }]);
});

test('the current season with playoffs needs no parameters', () => {
  assert.equal(statsPath(games(CURRENT_SEASON, true, true)), '/api/stats');
});

test('a past season and All pass the season', () => {
  assert.equal(statsPath(games('2', true, true)), '/api/stats?season=2');
  assert.equal(statsPath(games(ALL_SEASONS, true, true)), '/api/stats?season=all');
});

test('leaving playoffs out passes playoffs=false', () => {
  assert.equal(statsPath(games(CURRENT_SEASON, true, false)), '/api/stats?playoffs=false');
  assert.equal(statsPath(games('2', true, false)), '/api/stats?season=2&playoffs=false');
});

test('leaving the regular season out passes regular=false', () => {
  assert.equal(statsPath(games(CURRENT_SEASON, false, true)), '/api/stats?regular=false');
  assert.equal(statsPath(games(ALL_SEASONS, false, true)), '/api/stats?season=all&regular=false');
});

test('the default filter asks for the current season without playoffs', () => {
  assert.equal(statsPath(DEFAULT_STATS_FILTER), '/api/stats?playoffs=false');
  assert.equal(Object.isFrozen(DEFAULT_STATS_FILTER), true);
});

test('each season and choice of games caches apart', () => {
  const choices = [[true, true], [true, false], [false, true], [false, false]];
  const keys = new Set([CURRENT_SEASON, '2', ALL_SEASONS].flatMap((season) =>
    choices.map(([regular, playoffs]) => statsKey(games(season, regular, playoffs)))));
  assert.equal(keys.size, 12);
});

test('only leaving both kinds of game out leaves none', () => {
  assert.equal(anyGames(games(CURRENT_SEASON, true, true)), true);
  assert.equal(anyGames(games(CURRENT_SEASON, true, false)), true);
  assert.equal(anyGames(games(CURRENT_SEASON, false, true)), true);
  assert.equal(anyGames(games(CURRENT_SEASON, false, false)), false);
});

test('draft stats for the current season need no parameters', () => {
  assert.equal(draftStatsPath(CURRENT_SEASON), '/api/draft-stats');
});

test('draft stats for a past season and for All pass the season', () => {
  assert.equal(draftStatsPath('7'), '/api/draft-stats?season=7');
  assert.equal(draftStatsPath(ALL_SEASONS), '/api/draft-stats?season=all');
});

// The counters a GET /api/stats row carries; combining adds each of them up.
const COUNTERS = [
  'activeTurns', 'playedTurns', 'teamTurns', 'gp', 'starts', 'finishes', 'k', 'd', 'allyKos', 'selfKos', 'w', 'l',
  'dealt', 'dealtDirect', 'dealtIndirect', 'dealtAllyDirect', 'dealtAllyIndirect',
  'taken', 'takenDirect', 'takenIndirect', 'takenSelf', 'recovered', 'healed', 'healedEnemy', 'crits',
  'startTurnTotal', 'startTurnGames',
];

// Season ids as /api/seasons orders them, newest first: ZST 4 is the site's own first league (id 1),
// the three before it were imported later (ids 2 to 4).
const ZST_1 = { id: 2, name: 'ZST 1' };
const ZST_2 = { id: 3, name: 'ZST 2' };
const ZST_3 = { id: 4, name: 'ZST 3' };
const ZST_4 = { id: 1, name: 'ZST 4' };
const NEWEST_FIRST = [ZST_4.id, ZST_3.id, ZST_2.id, ZST_1.id];
const UNLISTED_SEASON = { id: 99, name: 'Unlisted' };

// Shaped like one GET /api/stats row, every counter set to `amount`.
function statRow(pokemon, season, trainer, amount, extra = {}) {
  return {
    pokemon, dex: 25, sprite: pokemon.toLowerCase(), tier: 'C', tera: null,
    teamId: season.id, mine: false, trainer, team: `${trainer}'s team`,
    seasonId: season.id, season: season.name,
    ...Object.fromEntries(COUNTERS.map((key) => [key, amount])),
    ...extra,
  };
}

test('combining adds up every counter of a Pokemon across trainers and seasons', () => {
  const rows = [
    statRow('Pikachu', ZST_1, 'alice', 1),
    statRow('Gengar', ZST_2, 'carol', 5),
    statRow('Pikachu', ZST_4, 'bob', 2),
    statRow('pikachu', ZST_2, 'dave', 4),
  ];

  const combined = combineByPokemon(rows, NEWEST_FIRST);

  assert.deepEqual(combined.map((r) => r.pokemon), ['Pikachu', 'Gengar']);
  for (const key of COUNTERS) {
    assert.equal(combined[0][key], 7, key);
    assert.equal(combined[1][key], 5, key);
  }
});

test('a combined row looks like the Pokemon did in the newest season it was used', () => {
  const rows = [
    statRow('Pikachu', ZST_1, 'alice', 1, { tier: 'C', tera: 'Fire', sprite: 'old', dex: 1 }),
    statRow('Pikachu', ZST_4, 'bob', 1, { tier: 'S', tera: null, sprite: 'new', dex: 2, dexNumber: 2 }),
    statRow('Pikachu', ZST_3, 'carol', 1, { tier: 'A', tera: 'Water', sprite: 'middle', dex: 3 }),
  ];

  const [pikachu] = combineByPokemon(rows, NEWEST_FIRST);

  assert.deepEqual([pikachu.tier, pikachu.tera, pikachu.sprite, pikachu.dex, pikachu.dexNumber], ['S', null, 'new', 2, 2]);
});

test('a combined row takes the most recent tier, not the tier of its newest pick', () => {
  const rows = [
    statRow('Cloyster', ZST_1, 'alice', 1, { tier: 'C', currentTier: 'B' }),
    statRow('Cloyster', ZST_2, 'bob', 1, { tier: 'C', currentTier: 'B' }),
  ];

  assert.equal(combineByPokemon(rows, NEWEST_FIRST)[0].tier, 'B');
});

test('a season the list does not know counts as the oldest', () => {
  const rows = [statRow('Pikachu', UNLISTED_SEASON, 'alice', 1, { tier: 'S' }), statRow('Pikachu', ZST_1, 'bob', 1, { tier: 'B' })];

  assert.equal(combineByPokemon(rows, NEWEST_FIRST)[0].tier, 'B');
});

test('two rows of one season take their look from the first', () => {
  const rows = [statRow('Pikachu', ZST_1, 'alice', 1, { tier: 'B' }), statRow('Pikachu', ZST_1, 'bob', 1, { tier: 'C' })];

  assert.equal(combineByPokemon(rows, NEWEST_FIRST)[0].tier, 'B');
});

test('a combined row belongs to no trainer or team', () => {
  const [pikachu] = combineByPokemon([statRow('Pikachu', ZST_1, 'alice', 1), statRow('Pikachu', ZST_2, 'bob', 1)], NEWEST_FIRST);

  assert.deepEqual([pikachu.trainer, pikachu.team, pikachu.teamId], [null, null, null]);
});

test('a combined row is mine when any of its rows is', () => {
  const rows = [
    statRow('Pikachu', ZST_1, 'alice', 1),
    statRow('Pikachu', ZST_2, 'me', 1, { mine: true }),
    statRow('Gengar', ZST_1, 'alice', 1),
  ];

  assert.deepEqual(combineByPokemon(rows, NEWEST_FIRST).map((r) => r.mine), [true, false]);
});

test('a combined row lists its seasons once each, oldest first', () => {
  const rows = [
    statRow('Pikachu', ZST_4, 'alice', 1),
    statRow('Pikachu', ZST_2, 'bob', 1),
    statRow('Pikachu', ZST_1, 'carol', 1),
    statRow('Pikachu', ZST_2, 'dave', 1),
  ];

  assert.deepEqual(combineByPokemon(rows, NEWEST_FIRST)[0].seasons, [ZST_1, ZST_2, ZST_4]);
});

test('a Pokemon used once still combines to a row of its own', () => {
  const [gengar] = combineByPokemon([statRow('Gengar', ZST_3, 'carol', 5)], NEWEST_FIRST);

  assert.deepEqual([gengar.gp, gengar.trainer, gengar.seasons], [5, null, [ZST_3]]);
});

test('combining leaves the loaded rows as they were', () => {
  const rows = [statRow('Pikachu', ZST_1, 'alice', 1), statRow('Pikachu', ZST_2, 'bob', 2)];
  const before = JSON.stringify(rows);

  combineByPokemon(rows, NEWEST_FIRST);

  assert.equal(JSON.stringify(rows), before);
});

test('no rows combine to none', () => {
  assert.deepEqual(combineByPokemon([], NEWEST_FIRST), []);
});

test('the Season cell names a row\'s season, or every season of a combined row', () => {
  const rows = [statRow('Pikachu', ZST_4, 'alice', 1), statRow('Pikachu', ZST_1, 'bob', 1)];

  assert.equal(seasonLabel(rows[0]), 'ZST 4');
  assert.equal(seasonLabel(combineByPokemon(rows, NEWEST_FIRST)[0]), 'ZST 1, 4');
});

test('a combined row names each league once before its season numbers', () => {
  const row = { seasons: [ZST_1, ZST_2, { id: 7, name: 'Spring Cup' }, { id: 8, name: 'Gen 9 2' }, ZST_4] };

  assert.equal(seasonLabel(row), 'ZST 1, 2, Spring Cup, Gen 9 2, ZST 4');
  assert.equal(seasonLabel({ seasons: [ZST_1, ZST_2, ZST_4] }), 'ZST 1, 2, 4');
});

test('the Season column sorts by a row\'s newest season', () => {
  const combined = combineByPokemon([statRow('Pikachu', ZST_1, 'alice', 1), statRow('Pikachu', ZST_2, 'bob', 1)], NEWEST_FIRST)[0];

  assert.equal(seasonSortValue(statRow('Pikachu', ZST_4, 'alice', 1), NEWEST_FIRST), 4);
  assert.equal(seasonSortValue(statRow('Pikachu', ZST_3, 'alice', 1), NEWEST_FIRST), 3);
  assert.equal(seasonSortValue(statRow('Pikachu', ZST_1, 'alice', 1), NEWEST_FIRST), 1);
  assert.equal(seasonSortValue(combined, NEWEST_FIRST), 2);
  assert.equal(seasonSortValue(statRow('Pikachu', UNLISTED_SEASON, 'alice', 1), NEWEST_FIRST), 0);
});

// Shaped like GET /api/drafts: one per league, the current season's first.
const drafts = [
  { id: 9, leagueId: 3, league: 'ZST 6', state: 'Running' },
  { id: 8, leagueId: 2, league: 'ZST 5', state: 'Complete' },
];

test('the current season shows the newest draft', () => {
  assert.equal(draftForSeason(drafts, CURRENT_SEASON).id, 9);
});

test('a past season shows the draft of its own league', () => {
  assert.equal(draftForSeason(drafts, '2').id, 8);
});

test('a season with no draft shows none', () => {
  assert.equal(draftForSeason(drafts, '1'), null);
  assert.equal(draftForSeason([], CURRENT_SEASON), null);
});

test('the current season reads the default pool', () => {
  assert.equal(poolPath(CURRENT_SEASON), '/api/pool');
});

test('a past season reads its own league\'s pool', () => {
  assert.equal(poolPath('2'), '/api/pool?season=2');
});

test("the current season's tier shifts need no season", () => {
  assert.equal(tierShiftsPath(CURRENT_SEASON), '/api/tier-shifts');
});

test("a past season's tier shifts name its league", () => {
  assert.equal(tierShiftsPath('2'), '/api/tier-shifts?season=2');
});

test("the current season's bans need no season", () => {
  assert.equal(bansPath(CURRENT_SEASON), '/api/admin/bans');
  assert.equal(banPath('move', 'swagger', CURRENT_SEASON), '/api/admin/bans/move/swagger');
});

test("a past season's bans name its league", () => {
  assert.equal(bansPath('2'), '/api/admin/bans?season=2');
  assert.equal(banPath('item', 'firegem', '2'), '/api/admin/bans/item/firegem?season=2');
});

test("the current season's pokedex needs no season", () => {
  assert.equal(pokedexPath(CURRENT_SEASON), '/api/admin/pokedex');
});

test("a past season's pokedex names its league", () => {
  assert.equal(pokedexPath('2'), '/api/admin/pokedex?season=2');
});

test("an edit to a current season's pokedex row needs no season", () => {
  assert.equal(pokedexEntryPath(11, CURRENT_SEASON), '/api/admin/pokedex/11');
});

test("an edit to a past season's pokedex row names its league", () => {
  assert.equal(pokedexEntryPath(11, '2'), '/api/admin/pokedex/11?season=2');
});

test('the current season shows the current league', () => {
  assert.equal(seasonLeagueId(CURRENT_SEASON, 7), 7);
});

test('a past season shows its own league', () => {
  assert.equal(seasonLeagueId('2', 7), 2);
});

test("the current season's teams and rosters need no season", () => {
  assert.equal(teamsPath(CURRENT_SEASON), '/api/teams');
  assert.equal(teamPath('42', CURRENT_SEASON), '/api/players/42/team');
});

test("a past season's teams and rosters name its league", () => {
  assert.equal(teamsPath('2'), '/api/teams?season=2');
  assert.equal(teamPath('a b', '2'), '/api/players/a%20b/team?season=2');
});

test('the start turn average is the summed start turns over the games entered', () => {
  assert.equal(startTurnAverage({ startTurnTotal: 7, startTurnGames: 4 }), 1.75);
});

test('a mon that never entered has no start turn average', () => {
  assert.equal(startTurnAverage({ startTurnTotal: 0, startTurnGames: 0 }), null);
});

test('combining averages the start turn over every game entered, not over the seasons', () => {
  const rows = [
    statRow('Pikachu', ZST_1, 'alice', 0, { startTurnTotal: 3, startTurnGames: 3 }),
    statRow('Pikachu', ZST_4, 'bob', 0, { startTurnTotal: 9, startTurnGames: 1 }),
  ];

  const [pikachu] = combineByPokemon(rows, NEWEST_FIRST);

  assert.equal(startTurnAverage(pikachu), 3);
});

test('a row in the current league opens the current season, any other its own', () => {
  assert.equal(seasonOfLeague(3, 3), CURRENT_SEASON);
  assert.equal(seasonOfLeague(1, 3), '1');
});

test('a row with no league opens the current season', () => {
  assert.equal(seasonOfLeague(null, 3), CURRENT_SEASON);
  assert.equal(seasonOfLeague(undefined, 3), CURRENT_SEASON);
});

test('a one-season selection wins over the row season', () => {
  assert.equal(rowSeason('1', 2, 3), '1');
  assert.equal(rowSeason(CURRENT_SEASON, 1, 3), CURRENT_SEASON);
});

test('under All each row opens its own season', () => {
  assert.equal(rowSeason(ALL_SEASONS, 1, 3), '1');
  assert.equal(rowSeason(ALL_SEASONS, 3, 3), CURRENT_SEASON);
});

const honours = (playoffApps, finalsApps, championships, place) => ({ playoffApps, finalsApps, championships, place });

test('combining adds up each playoff stage over the seasons that settle it', () => {
  const rows = [
    statRow('Pikachu', ZST_1, 'alice', 1, honours(1, 1, 1, 2)),
    statRow('Pikachu', ZST_3, 'bob', 1, honours(1, 0, 0, 1)),
    statRow('Pikachu', ZST_4, 'alice', 1, honours(null, null, null, null)),
  ];

  const [pikachu] = combineByPokemon(rows, NEWEST_FIRST);

  assert.deepEqual([pikachu.playoffApps, pikachu.finalsApps, pikachu.championships], [2, 1, 1]);
  assert.deepEqual(pikachu.unsettled.playoffApps, [ZST_4]);
  assert.deepEqual(pikachu.unsettled.place, [ZST_4]);
});

test('a stage no season has settled combines to nothing, never zero', () => {
  const rows = [
    statRow('Gengar', ZST_3, 'carol', 1, honours(null, null, null, null)),
    statRow('Gengar', ZST_4, 'carol', 1, honours(null, null, null, null)),
  ];

  const [gengar] = combineByPokemon(rows, NEWEST_FIRST);

  assert.deepEqual([gengar.playoffApps, gengar.finalsApps, gengar.championships, gengar.place], [null, null, null, null]);
  assert.equal(honourText(gengar, 'playoffApps'), null);
  assert.equal(placeText(gengar), null);
});

test('the best place keeps every season it came in, oldest first', () => {
  const rows = [
    statRow('Pikachu', ZST_4, 'alice', 1, honours(0, 0, 0, 1)),
    statRow('Pikachu', ZST_1, 'bob', 1, honours(0, 0, 0, 1)),
    statRow('Pikachu', ZST_2, 'carol', 1, honours(0, 0, 0, 5)),
  ];

  const [pikachu] = combineByPokemon(rows, NEWEST_FIRST);

  assert.equal(pikachu.place, 1);
  assert.equal(placeText(pikachu), '1st (ZST 1, 4)');
});

test('combining counts the seasons it finished in each place', () => {
  const rows = [
    statRow('Pikachu', ZST_1, 'alice', 1, honours(0, 0, 0, 2)),
    statRow('Pikachu', ZST_2, 'bob', 1, honours(0, 0, 0, 3)),
    statRow('Pikachu', ZST_3, 'carol', 1, honours(0, 0, 0, 2)),
    statRow('Pikachu', ZST_4, 'alice', 1, honours(null, null, null, null)),
  ];

  assert.deepEqual(combineByPokemon(rows, NEWEST_FIRST)[0].placeCounts, { 2: 2, 3: 1 });
});

// One combined row per Pokemon, from its regular-season place in each season.
const placed = (pokemon, ...seasonPlaces) => combineByPokemon(
  seasonPlaces.map(([season, place]) => statRow(pokemon, season, 'alice', 1, honours(0, 0, 0, place))),
  NEWEST_FIRST)[0];
const byPlacement = (rows) => [...rows].sort((a, b) => comparePlacement(a, b, NEWEST_FIRST)).map((r) => r.pokemon);

test('one better place beats any number of worse ones', () => {
  const once = placed('Abra', [ZST_4, 1]);
  const often = placed('Onix', [ZST_1, 2], [ZST_2, 2], [ZST_3, 2]);

  assert.deepEqual(byPlacement([often, once]), ['Abra', 'Onix']);
});

test('the same best place reached more often ranks first', () => {
  const twice = placed('Abra', [ZST_3, 2], [ZST_4, 2]);
  const once = placed('Onix', [ZST_1, 2], [ZST_2, 5]);

  assert.deepEqual(byPlacement([once, twice]), ['Abra', 'Onix']);
});

test('lower places break ties only between rows equal on every place above them', () => {
  const third = placed('Abra', [ZST_3, 2], [ZST_4, 3]);
  const fourths = placed('Onix', [ZST_1, 2], [ZST_2, 4], [ZST_4, 4]);
  const fourth = placed('Zubat', [ZST_1, 2], [ZST_2, 4]);

  assert.deepEqual(byPlacement([fourth, fourths, third]), ['Abra', 'Onix', 'Zubat']);
});

test('equal on every place, the one that reached its best place in an earlier season ranks first', () => {
  const later = placed('Abra', [ZST_3, 1], [ZST_4, 3]);
  const earlier = placed('Onix', [ZST_2, 1], [ZST_1, 3]);

  assert.deepEqual(byPlacement([later, earlier]), ['Onix', 'Abra']);
});

test('season rows with the same place sort the earlier season first', () => {
  const rows = [ZST_4, ZST_1, ZST_3].map((season) => statRow('Abra', season, 'alice', 1, honours(0, 0, 0, 2)));

  assert.deepEqual([...rows].sort((a, b) => comparePlacement(a, b, NEWEST_FIRST)).map((r) => r.season), ['ZST 1', 'ZST 3', 'ZST 4']);
});

test('a stage cell marks a total that leaves a season out with +', () => {
  const settled = statRow('Snorlax', ZST_1, 'bob', 1, honours(2, 1, 0, 3));
  const open = { ...settled, unsettled: { playoffApps: [ZST_4], finalsApps: [] } };

  assert.equal(honourText(settled, 'playoffApps'), '2');
  assert.equal(honourText(open, 'playoffApps'), '2+');
  assert.equal(honourText(open, 'finalsApps'), '1');
});

test('the note names the seasons a cell leaves out, and nothing when it leaves none', () => {
  const row = statRow('Snorlax', ZST_4, 'bob', 1, honours(null, null, null, 3));
  const combined = { ...row, unsettled: { playoffApps: [ZST_3, ZST_4], place: [] } };

  assert.equal(unsettledNote(row, 'playoffApps'), 'Not settled or not recorded: ZST 4');
  assert.equal(unsettledNote(row, 'place'), '');
  assert.equal(unsettledNote(combined, 'playoffApps'), 'Not settled or not recorded: ZST 3, 4');
  assert.equal(unsettledNote(combined, 'place'), '');
});

test('a season row shows its place as an ordinal', () => {
  assert.equal(placeText(statRow('Eevee', ZST_3, 'alice', 1, honours(0, 0, 0, 4))), '4th');
  assert.deepEqual([1, 2, 3, 4, 11, 12, 13, 21, 22, 23].map(ordinal),
    ['1st', '2nd', '3rd', '4th', '11th', '12th', '13th', '21st', '22nd', '23rd']);
});
