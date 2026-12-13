'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

// ── league data ──────────────────────────────────────────────────────────

// Shaped like GET /api/seasons: newest first, the newest flagged current.
const SEASONS = [
  { id: 1, name: 'ZST 4', current: true },
  { id: 4, name: 'ZST 3', current: false },
  { id: 2, name: 'ZST 1', current: false },
];
const [ZST_4, ZST_3, ZST_1] = SEASONS;

const COUNTERS = [
  'activeTurns', 'playedTurns', 'teamTurns', 'gp', 'starts', 'finishes', 'k', 'd', 'allyKos',
  'selfKos', 'w', 'l', 'dealt', 'dealtDirect', 'dealtIndirect', 'dealtAllyDirect',
  'dealtAllyIndirect', 'taken', 'takenDirect', 'takenIndirect', 'takenSelf', 'recovered',
  'healed', 'healedEnemy', 'crits', 'startTurnTotal', 'startTurnGames',
];

// One row of GET /api/stats: a trainer's pick in one season.
function pick(pokemon, season, trainer, tier, played) {
  return {
    pokemon, dex: 1, sprite: pokemon.toLowerCase(), tier, tera: null, teamId: 1, mine: false,
    trainer, team: `Team ${trainer}`, seasonId: season.id, season: season.name,
    ...Object.fromEntries(COUNTERS.map((counter) => [counter, 0])),
    ...played,
  };
}

// Playoff stages and regular-season place; ZST 4 is still running, so it settles none.
const honours = (playoffApps, finalsApps, championships, place) => ({ playoffApps, finalsApps, championships, place });
const OPEN = honours(null, null, null, null);

const PICKS = [
  pick('Pikachu', ZST_1, 'alice', 'A', { gp: 4, k: 5, d: 2, w: 3, l: 1, startTurnTotal: 6, startTurnGames: 4, ...honours(1, 1, 1, 2) }),
  pick('Snorlax', ZST_1, 'bob', 'S', { gp: 5, k: 2, d: 4, w: 2, l: 3, startTurnTotal: 10, startTurnGames: 5, ...honours(0, 0, 0, 3) }),
  pick('Pikachu', ZST_3, 'bob', 'B', { gp: 2, k: 1, d: 2, w: 0, l: 2, startTurnTotal: 3, startTurnGames: 2, ...honours(1, 0, 0, 1) }),
  pick('Eevee', ZST_3, 'alice', 'C', { gp: 2, k: 0, d: 4, w: 0, l: 2, currentTier: 'B', ...honours(0, 0, 0, 4) }),
  pick('Pikachu', ZST_4, 'alice', 'A', { gp: 3, k: 4, d: 1, w: 2, l: 1, startTurnTotal: 3, startTurnGames: 3, ...OPEN }),
  pick('Gengar', ZST_4, 'bob', 'B', { gp: 1, k: 4, d: 0, w: 1, l: 0, startTurnTotal: 4, startTurnGames: 1, ...OPEN }),
];

// ── driving the page ─────────────────────────────────────────────────────

const SEASON_FILTER = 'stats-filter-season';
const COMBINE = 'stats-filter-combine';
const TRAINER_FILTER = 'stats-filter-trainer';
const TIER_FILTER = 'stats-filter-tier';
const REGULAR = 'stats-filter-regular';
const PLAYOFFS = 'stats-filter-playoffs';
const RESET = 'stats-reset';
const HEADER_WIDTH = 100;
const ALL = 'all';
const CURRENT = 'current';
const SORT_ARROW = / [▾▴]$/;

// Playoff games alone are bob's, so a request without the regular season returns only his picks.
function answer(path, picks) {
  const url = new URL(path, 'http://localhost');
  if (url.pathname === '/api/seasons') return SEASONS;
  const season = url.searchParams.get('season');
  const games = url.searchParams.get('regular') === 'false' ? picks.filter((row) => row.trainer === 'bob') : picks;
  if (season === ALL) return games;
  return games.filter((row) => row.seasonId === Number(season ?? ZST_4.id));
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function statsPage(picks = PICKS) {
  const page = loadPage();
  page.requests = [];
  page.evaluate('Auth').authFetch = async (path) => {
    page.requests.push(path);
    return { ok: true, status: 200, json: async () => answer(path, picks) };
  };
  await page.evaluate('ensureStats()');
  return page;
}

const statsRequests = (page) => page.requests.filter((path) => path.startsWith('/api/stats'));

async function choose(page, id, value) {
  const control = page.document.getElementById(id);
  if (typeof value === 'boolean') control.checked = value;
  else control.value = value;
  page.fire(control, 'change');
  await settled();
}

function header(page, label) {
  return table(page).head.find((th) => th.textContent.replace(SORT_ARROW, '') === label);
}

function clickHeader(page, label) {
  page.fire(header(page, label), 'click');
}

// The rendered table: its header cells, and each body row keyed by column label.
function table(page) {
  const body = page.document.getElementById('stats-body');
  const [rendered] = body.children;
  assert.equal(rendered?.tagName, 'TABLE', body.textContent);
  const [thead, tbody] = rendered.children;
  const head = thead.children[0].children;
  const labels = head.map((th) => th.textContent.replace(SORT_ARROW, ''));
  const rows = tbody.children.map((tr) =>
    Object.fromEntries(tr.children.map((td, column) => [labels[column], td.textContent])));
  return { rendered, head, labels, rows };
}

// Lays the header row out side by side, each header HEADER_WIDTH wide, so a drag can measure it.
function layOut(page) {
  table(page).head.forEach((th, column) => {
    th.getBoundingClientRect = () => ({ left: column * HEADER_WIDTH, width: HEADER_WIDTH });
  });
}

const centreOf = (page, label) => table(page).labels.indexOf(label) * HEADER_WIDTH + HEADER_WIDTH / 2;

// Presses a header with the mouse, moves to x and lets go.
function drag(page, label, x) {
  layOut(page);
  const th = header(page, label);
  const start = centreOf(page, label);
  const pointer = { pointerId: 1, pointerType: 'mouse', button: 0 };
  page.fire(th, 'pointerdown', { ...pointer, clientX: start });
  page.fire(th, 'pointermove', { ...pointer, clientX: x });
  page.fire(th, 'pointerup', { ...pointer, clientX: x });
}

const sortedBy = (page) => table(page).head.map((th) => th.textContent).find((text) => SORT_ARROW.test(text));
const combineOffered = (page) => !page.document.getElementById(COMBINE).closest('label').hidden;
const summary = (page) => page.document.getElementById('stats-summary').textContent;
const cells = (page, ...labels) => table(page).rows.map((row) => labels.map((label) => row[label]));

// ── tests ────────────────────────────────────────────────────────────────

test('every script index.html lists loads without throwing', () => {
  const page = loadPage();

  assert.deepEqual(page.scripts.slice(-2), ['nav-logic.js', 'app.js']);
  assert.equal(typeof page.evaluate('ensureStats'), 'function');
});

test('a season lists its picks, each with its season after the trainer, and offers no Combine', async () => {
  const page = await statsPage();

  assert.deepEqual(table(page).labels.slice(0, 5), ['', 'Pokémon', 'Trainer', 'Season', 'GP']);
  assert.deepEqual(cells(page, 'Pokémon', 'Trainer', 'Season'), [
    ['Gengar', 'bob', 'ZST 4'],
    ['Pikachu', 'alice', 'ZST 4'],
  ]);
  assert.equal(combineOffered(page), false);
});

test('a past season names itself on every row', async () => {
  const page = await statsPage();

  await choose(page, SEASON_FILTER, String(ZST_3.id));

  assert.deepEqual(cells(page, 'Pokémon', 'Season'), [['Pikachu', 'ZST 3'], ['Eevee', 'ZST 3']]);
  assert.equal(combineOffered(page), false);
});

test('All adds a Pokemon\'s picks together across trainers and seasons, with no Trainer column', async () => {
  const page = await statsPage();

  await choose(page, SEASON_FILTER, ALL);

  const { labels, rows } = table(page);
  assert.deepEqual(labels.slice(0, 4), ['', 'Pokémon', 'Season', 'GP']);
  assert.equal(labels.includes('Trainer'), false);
  assert.equal(rows.every((row) => Object.keys(row).length === labels.length), true);
  assert.deepEqual(cells(page, 'Pokémon', 'Season', 'GP', 'KOs', 'Faints', '+/−', 'W–L', 'Win%'), [
    ['Pikachu', 'ZST 1, 3, 4', '9', '10', '5', '+5', '5–4', '56%'],
    ['Gengar', 'ZST 4', '1', '4', '0', '+4', '1–0', '100%'],
    ['Snorlax', 'ZST 1', '5', '2', '4', '-2', '2–3', '40%'],
    ['Eevee', 'ZST 3', '2', '0', '4', '-4', '0–2', '0%'],
  ]);
  assert.equal(combineOffered(page), true);
  assert.equal(page.document.getElementById(COMBINE).checked, true);
  assert.equal(summary(page), '4 mons · sort by any column');
});

test('unticking Combine lists every pick apart, season by season', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);

  await choose(page, COMBINE, false);

  assert.deepEqual(table(page).labels.slice(0, 4), ['', 'Pokémon', 'Trainer', 'Season']);
  assert.deepEqual(cells(page, 'Pokémon', 'Trainer', 'Season', 'GP'), [
    ['Gengar', 'bob', 'ZST 4', '1'],
    ['Pikachu', 'alice', 'ZST 1', '4'],
    ['Pikachu', 'alice', 'ZST 4', '3'],
    ['Pikachu', 'bob', 'ZST 3', '2'],
    ['Snorlax', 'bob', 'ZST 1', '5'],
    ['Eevee', 'alice', 'ZST 3', '2'],
  ]);
  assert.equal(combineOffered(page), true);
  assert.equal(summary(page), '6 mons · sort by any column');
});

test('a combined row takes its tier from the newest season it was used in', async () => {
  const page = await statsPage();

  await choose(page, SEASON_FILTER, ALL);

  const [pikachu] = table(page).rendered.children[1].children;
  assert.equal(pikachu.classList.contains('tier--A'), true);
});

const rowOf = (page, pokemon) =>
  table(page).rendered.children[1].children.find((tr) => tr.textContent.includes(pokemon));

test('a combined row takes the most recent tier, a season row the tier it had then', async () => {
  const page = await statsPage();

  await choose(page, SEASON_FILTER, ALL);
  assert.equal(rowOf(page, 'Eevee').classList.contains('tier--B'), true);

  await choose(page, COMBINE, false);
  assert.equal(rowOf(page, 'Eevee').classList.contains('tier--C'), true);

  await choose(page, SEASON_FILTER, String(ZST_3.id));
  assert.equal(rowOf(page, 'Eevee').classList.contains('tier--C'), true);
});

test('the Tier filter matches a combined row by its most recent tier', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);

  await choose(page, TIER_FILTER, 'B');
  assert.equal(cells(page, 'Pokémon').some(([name]) => name === 'Eevee'), true);

  await choose(page, TIER_FILTER, 'C');
  assert.equal(cells(page, 'Pokémon').some(([name]) => name === 'Eevee'), false);
});

test('the Trainer and Tier filters narrow the picks before they are combined', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);

  await choose(page, TRAINER_FILTER, 'bob');

  assert.deepEqual(cells(page, 'Pokémon', 'Season', 'GP'), [
    ['Gengar', 'ZST 4', '1'],
    ['Pikachu', 'ZST 3', '2'],
    ['Snorlax', 'ZST 1', '5'],
  ]);
  assert.equal(summary(page), '3 of 4 mons · sort by any column');

  await choose(page, TIER_FILTER, 'B');

  assert.deepEqual(cells(page, 'Pokémon', 'Season'), [['Gengar', 'ZST 4'], ['Pikachu', 'ZST 3']]);
  assert.equal(summary(page), '2 of 4 mons · sort by any column');
});

test('a table sorted by Trainer falls back to the default sort once combined', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);
  clickHeader(page, 'Trainer');
  assert.equal(sortedBy(page), 'Trainer ▴');

  await choose(page, COMBINE, true);

  assert.equal(sortedBy(page), '+/− ▾');
  assert.deepEqual(cells(page, 'Pokémon'), [['Pikachu'], ['Gengar'], ['Snorlax'], ['Eevee']]);
});

test('the Season column sorts by season, a combined row by its newest', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);

  clickHeader(page, 'Season');

  assert.equal(sortedBy(page), 'Season ▴');
  assert.deepEqual(cells(page, 'Season').flat(), ['ZST 1', 'ZST 1', 'ZST 3', 'ZST 3', 'ZST 4', 'ZST 4']);

  clickHeader(page, 'Season');
  await choose(page, COMBINE, true);

  assert.equal(sortedBy(page), 'Season ▾');
  assert.deepEqual(cells(page, 'Pokémon', 'Season'), [
    ['Pikachu', 'ZST 1, 3, 4'],
    ['Gengar', 'ZST 4'],
    ['Eevee', 'ZST 3'],
    ['Snorlax', 'ZST 1'],
  ]);
});

test('leaving All brings the Trainer column back and withdraws Combine', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);

  await choose(page, SEASON_FILTER, CURRENT);

  assert.equal(combineOffered(page), false);
  assert.deepEqual(cells(page, 'Pokémon', 'Trainer', 'Season'), [
    ['Gengar', 'bob', 'ZST 4'],
    ['Pikachu', 'alice', 'ZST 4'],
  ]);
});

test('All remembers Combine was unticked', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);
  await choose(page, SEASON_FILTER, CURRENT);

  await choose(page, SEASON_FILTER, ALL);

  assert.equal(combineOffered(page), true);
  assert.equal(page.document.getElementById(COMBINE).checked, false);
  assert.equal(table(page).labels.includes('Trainer'), true);
  assert.equal(table(page).rows.length, PICKS.length);
});

test('the first load shows the current season\'s regular season without playoffs', async () => {
  const page = await statsPage();

  assert.deepEqual(statsRequests(page), ['/api/stats?playoffs=false']);
  assert.equal(page.document.getElementById(REGULAR).checked, true);
  assert.equal(page.document.getElementById(PLAYOFFS).checked, false);
  assert.equal(page.document.getElementById(SEASON_FILTER).value, CURRENT);
});

test('unticking Regular Season refetches without it', async () => {
  const page = await statsPage();
  await choose(page, PLAYOFFS, true);

  await choose(page, REGULAR, false);

  assert.deepEqual(statsRequests(page).slice(-1), ['/api/stats?regular=false']);
  assert.deepEqual(cells(page, 'Pokémon', 'Trainer'), [['Gengar', 'bob']]);
});

test('with neither kind of game ticked the table is empty and nothing is fetched', async () => {
  const page = await statsPage();
  await choose(page, TRAINER_FILTER, 'alice');
  const fetched = statsRequests(page).length;

  await choose(page, REGULAR, false);

  assert.equal(statsRequests(page).length, fetched);
  assert.deepEqual(table(page).rows, []);
  assert.equal(summary(page), '0 mons · sort by any column');
  assert.equal(page.document.getElementById(TRAINER_FILTER).value, 'alice');

  await choose(page, REGULAR, true);

  assert.deepEqual(cells(page, 'Pokémon', 'Trainer'), [['Pikachu', 'alice']]);
});

test('dragging a header moves its column, cells and all', async () => {
  const page = await statsPage();

  drag(page, 'KOs', centreOf(page, 'GP') - HEADER_WIDTH / 4);

  assert.deepEqual(table(page).labels.slice(0, 6), ['', 'Pokémon', 'Trainer', 'Season', 'KOs', 'GP']);
  assert.deepEqual(cells(page, 'Pokémon', 'KOs', 'GP'), [['Gengar', '4', '1'], ['Pikachu', '4', '3']]);
  assert.equal(sortedBy(page), '+/− ▾');
});

test('a column dragged right lands where it was dropped', async () => {
  const page = await statsPage();

  drag(page, 'Season', centreOf(page, 'GP') + HEADER_WIDTH / 4);

  assert.deepEqual(table(page).labels.slice(0, 5), ['', 'Pokémon', 'Trainer', 'GP', 'Season']);
});

test('a press that barely moves sorts instead of dragging', async () => {
  const page = await statsPage();
  const before = table(page).labels;

  drag(page, 'KOs', centreOf(page, 'KOs') + 2);
  clickHeader(page, 'KOs');

  assert.deepEqual(table(page).labels, before);
  assert.equal(sortedBy(page), 'KOs ▾');
});

test('the Pokémon and Trainer columns stay put', async () => {
  const page = await statsPage();

  drag(page, 'Trainer', centreOf(page, 'Win%'));
  drag(page, 'Pokémon', centreOf(page, 'Win%'));

  assert.deepEqual(table(page).labels.slice(0, 4), ['', 'Pokémon', 'Trainer', 'Season']);
});

test('the column order holds across seasons and Combine', async () => {
  const page = await statsPage();
  drag(page, 'Faints', centreOf(page, 'Season') - HEADER_WIDTH / 4);

  await choose(page, SEASON_FILTER, ALL);

  assert.deepEqual(table(page).labels.slice(0, 4), ['', 'Pokémon', 'Faints', 'Season']);

  await choose(page, COMBINE, false);

  assert.deepEqual(table(page).labels.slice(0, 5), ['', 'Pokémon', 'Trainer', 'Faints', 'Season']);
});

test('Reset puts every filter, the sort and the column order back to their defaults', async () => {
  const page = await statsPage();
  const defaults = table(page).labels;
  drag(page, 'Win%', centreOf(page, 'Season'));
  clickHeader(page, 'GP');
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);
  await choose(page, PLAYOFFS, true);
  await choose(page, REGULAR, false);
  await choose(page, TIER_FILTER, 'B');
  await choose(page, TRAINER_FILTER, 'bob');

  page.fire(page.document.getElementById(RESET), 'click');
  await settled();

  const control = (id) => page.document.getElementById(id);
  assert.deepEqual(table(page).labels, defaults);
  assert.equal(sortedBy(page), '+/− ▾');
  assert.equal(control(SEASON_FILTER).value, CURRENT);
  assert.equal(control(REGULAR).checked, true);
  assert.equal(control(PLAYOFFS).checked, false);
  assert.equal(control(TIER_FILTER).value, ALL);
  assert.equal(control(TRAINER_FILTER).value, ALL);
  assert.equal(combineOffered(page), false);
  assert.deepEqual(cells(page, 'Pokémon', 'Trainer'), [['Gengar', 'bob'], ['Pikachu', 'alice']]);

  await choose(page, SEASON_FILTER, ALL);

  assert.equal(control(COMBINE).checked, true);
  assert.equal(table(page).labels.includes('Trainer'), false);
});

test('Start Turn Avg shows each pick average and a dash for a mon that never entered', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);

  assert.deepEqual(cells(page, 'Pokémon', 'Trainer', 'Season', 'Start Turn Avg'), [
    ['Gengar', 'bob', 'ZST 4', '4.0'],
    ['Pikachu', 'alice', 'ZST 1', '1.5'],
    ['Pikachu', 'alice', 'ZST 4', '1.0'],
    ['Pikachu', 'bob', 'ZST 3', '1.5'],
    ['Snorlax', 'bob', 'ZST 1', '2.0'],
    ['Eevee', 'alice', 'ZST 3', '–'],
  ]);
});

test('Combine averages the start turn over every game the Pokemon entered', async () => {
  const page = await statsPage();

  await choose(page, SEASON_FILTER, ALL);

  assert.deepEqual(cells(page, 'Pokémon', 'Start Turn Avg'), [
    ['Pikachu', '1.3'], ['Gengar', '4.0'], ['Snorlax', '2.0'], ['Eevee', '–'],
  ]);
});

test('Start Turn Avg sorts lowest first, ties going to the most games played, and a mon that never entered last', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);

  clickHeader(page, 'Start Turn Avg');

  assert.equal(sortedBy(page), 'Start Turn Avg ▴');
  assert.deepEqual(cells(page, 'Pokémon', 'Trainer', 'Season'), [
    ['Pikachu', 'alice', 'ZST 4'],
    ['Pikachu', 'alice', 'ZST 1'],
    ['Pikachu', 'bob', 'ZST 3'],
    ['Snorlax', 'bob', 'ZST 1'],
    ['Gengar', 'bob', 'ZST 4'],
    ['Eevee', 'alice', 'ZST 3'],
  ]);
});

test('reversing Start Turn Avg sorts highest first, ties still going to the most games played', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);

  clickHeader(page, 'Start Turn Avg');
  clickHeader(page, 'Start Turn Avg');

  assert.equal(sortedBy(page), 'Start Turn Avg ▾');
  assert.deepEqual(cells(page, 'Pokémon', 'Trainer', 'Season'), [
    ['Gengar', 'bob', 'ZST 4'],
    ['Snorlax', 'bob', 'ZST 1'],
    ['Pikachu', 'alice', 'ZST 1'],
    ['Pikachu', 'bob', 'ZST 3'],
    ['Pikachu', 'alice', 'ZST 4'],
    ['Eevee', 'alice', 'ZST 3'],
  ]);
});

const HONOURS = ['Playoffs', 'Finals', 'Championships', 'Highest Placement'];

// Each body row's tooltip under a column, by the Pokemon in it.
function notes(page, label) {
  const { labels, rendered } = table(page);
  const [name, column] = [labels.indexOf('Pokémon'), labels.indexOf(label)];
  return Object.fromEntries(rendered.children[1].children.map((tr) => [tr.children[name].textContent, tr.children[column].title]));
}

test('each pick shows its playoff stages and place, and a dash for a season still running', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);

  assert.deepEqual(cells(page, 'Pokémon', 'Season', ...HONOURS), [
    ['Gengar', 'ZST 4', '–', '–', '–', '–'],
    ['Pikachu', 'ZST 1', '1', '1', '1', '2nd'],
    ['Pikachu', 'ZST 4', '–', '–', '–', '–'],
    ['Pikachu', 'ZST 3', '1', '0', '0', '1st'],
    ['Snorlax', 'ZST 1', '0', '0', '0', '3rd'],
    ['Eevee', 'ZST 3', '0', '0', '0', '4th'],
  ]);
  assert.equal(notes(page, 'Playoffs').Gengar, 'Not settled or not recorded: ZST 4');
  assert.equal(notes(page, 'Playoffs').Snorlax, '');
});

test('Combine adds up the settled seasons, marks a running one with + and names the best place\'s seasons', async () => {
  const page = await statsPage();

  await choose(page, SEASON_FILTER, ALL);

  assert.deepEqual(cells(page, 'Pokémon', ...HONOURS), [
    ['Pikachu', '2+', '1+', '1+', '1st (ZST 3)'],
    ['Gengar', '–', '–', '–', '–'],
    ['Snorlax', '0', '0', '0', '3rd (ZST 1)'],
    ['Eevee', '0', '0', '0', '4th (ZST 3)'],
  ]);
  assert.equal(notes(page, 'Championships').Pikachu, 'Not settled or not recorded: ZST 4');
  assert.equal(notes(page, 'Highest Placement').Pikachu, 'Not settled or not recorded: ZST 4');
  assert.equal(notes(page, 'Highest Placement').Snorlax, '');
});

test('Highest Placement sorts best first with an unplaced mon last, and Playoffs most first', async () => {
  const page = await statsPage();
  await choose(page, SEASON_FILTER, ALL);

  clickHeader(page, 'Highest Placement');
  assert.deepEqual(cells(page, 'Pokémon').flat(), ['Pikachu', 'Snorlax', 'Eevee', 'Gengar']);

  clickHeader(page, 'Playoffs');
  assert.deepEqual(cells(page, 'Pokémon').flat(), ['Pikachu', 'Snorlax', 'Eevee', 'Gengar']);
});

// Regular-season places only, so the sort's tie-breaks each decide one pair.
const PLACINGS = [
  pick('Abra', ZST_1, 'alice', 'C', honours(0, 0, 0, 2)),
  pick('Abra', ZST_4, 'alice', 'C', honours(0, 0, 0, 2)),
  pick('Bulbasaur', ZST_3, 'bob', 'C', honours(0, 0, 0, 1)),
  pick('Charmander', ZST_1, 'bob', 'C', honours(0, 0, 0, 2)),
  pick('Charmander', ZST_3, 'alice', 'C', honours(0, 0, 0, 3)),
  pick('Diglett', ZST_3, 'bob', 'C', honours(0, 0, 0, 2)),
  pick('Diglett', ZST_1, 'alice', 'C', honours(0, 0, 0, 3)),
  pick('Eevee', ZST_1, 'alice', 'C', honours(0, 0, 0, 2)),
  pick('Eevee', ZST_3, 'bob', 'C', honours(0, 0, 0, 4)),
  pick('Gengar', ZST_4, 'bob', 'C', OPEN),
];

test('Highest Placement ranks the best place first, then times in each place down, then the earlier season, unplaced last', async () => {
  const page = await statsPage(PLACINGS);
  await choose(page, SEASON_FILTER, ALL);

  clickHeader(page, 'Highest Placement');
  assert.deepEqual(cells(page, 'Pokémon').flat(), ['Bulbasaur', 'Abra', 'Charmander', 'Diglett', 'Eevee', 'Gengar']);

  clickHeader(page, 'Highest Placement');
  assert.deepEqual(cells(page, 'Pokémon').flat(), ['Eevee', 'Diglett', 'Charmander', 'Abra', 'Bulbasaur', 'Gengar']);
});

test('uncombined, Highest Placement puts the earlier season first within a place', async () => {
  const page = await statsPage(PLACINGS);
  await choose(page, SEASON_FILTER, ALL);
  await choose(page, COMBINE, false);

  clickHeader(page, 'Highest Placement');
  assert.deepEqual(cells(page, 'Highest Placement', 'Season'), [
    ['1st', 'ZST 3'],
    ['2nd', 'ZST 1'], ['2nd', 'ZST 1'], ['2nd', 'ZST 1'], ['2nd', 'ZST 3'], ['2nd', 'ZST 4'],
    ['3rd', 'ZST 1'], ['3rd', 'ZST 3'],
    ['4th', 'ZST 3'],
    ['–', 'ZST 4'],
  ]);
});
