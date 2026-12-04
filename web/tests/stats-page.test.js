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
  'healed', 'healedEnemy', 'crits',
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

const PICKS = [
  pick('Pikachu', ZST_1, 'alice', 'A', { gp: 4, k: 5, d: 2, w: 3, l: 1 }),
  pick('Snorlax', ZST_1, 'bob', 'S', { gp: 5, k: 2, d: 4, w: 2, l: 3 }),
  pick('Pikachu', ZST_3, 'bob', 'B', { gp: 2, k: 1, d: 2, w: 0, l: 2 }),
  pick('Eevee', ZST_3, 'alice', 'C', { gp: 2, k: 0, d: 4, w: 0, l: 2 }),
  pick('Pikachu', ZST_4, 'alice', 'A', { gp: 3, k: 4, d: 1, w: 2, l: 1 }),
  pick('Gengar', ZST_4, 'bob', 'B', { gp: 1, k: 4, d: 0, w: 1, l: 0 }),
];

// ── driving the page ─────────────────────────────────────────────────────

const SEASON_FILTER = 'stats-filter-season';
const COMBINE = 'stats-filter-combine';
const TRAINER_FILTER = 'stats-filter-trainer';
const TIER_FILTER = 'stats-filter-tier';
const ALL = 'all';
const CURRENT = 'current';
const SORT_ARROW = / [▾▴]$/;

function answer(path) {
  const url = new URL(path, 'http://localhost');
  if (url.pathname === '/api/seasons') return SEASONS;
  const season = url.searchParams.get('season');
  if (season === ALL) return PICKS;
  return PICKS.filter((row) => row.seasonId === Number(season ?? ZST_4.id));
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function statsPage() {
  const page = loadPage();
  page.evaluate('Auth').authFetch = async (path) => ({ ok: true, status: 200, json: async () => answer(path) });
  await page.evaluate('ensureStats()');
  return page;
}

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

const sortedBy = (page) => table(page).head.map((th) => th.textContent).find((text) => SORT_ARROW.test(text));
const combineOffered = (page) => !page.document.getElementById(COMBINE).closest('label').hidden;
const summary = (page) => page.document.getElementById('stats-summary').textContent;
const cells = (page, ...labels) => table(page).rows.map((row) => labels.map((label) => row[label]));

// ── tests ────────────────────────────────────────────────────────────────

test('every script index.html lists loads without throwing', () => {
  const page = loadPage();

  assert.deepEqual(page.scripts.slice(-2), ['archive-logic.js', 'app.js']);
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
    ['Pikachu', 'ZST 1, ZST 3, ZST 4', '9', '10', '5', '+5', '5–4', '56%'],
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
    ['Pikachu', 'ZST 1, ZST 3, ZST 4'],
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
