'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const SEASONS = [
  { id: 1, name: 'ZST 4', current: true },
  { id: 2, name: 'ZST 3', current: false },
];
const SEASON_FILTER = 'draftstats-filter-season';
const ALL = 'all';
const INSTANT_PICKS = 'Instant picks';
const PUT_ME_IN_COACH = 'Put Me In Coach!!!';
const DRAFTERS = 'Drafters';
const MINUTE = 60;
const HOUR = 60 * MINUTE;

function mon(name, extra) {
  return { name, sprite: name.toLowerCase(), dexNumber: 1, tier: 'A', trainer: 'alice', mine: false, ...extra };
}

function drafter(name, turns, medianSeconds, extra) {
  return { name, avatarUrl: null, mine: false, turns, medianSeconds, ...extra };
}

function draftStats(instantPicks, putMeInCoach, drafters = []) {
  return {
    leagueId: 1, totalPicks: 4,
    pokemon: { instantPicks, mostRejected: [], putMeInCoach, undraftables: [] },
    tera: { mostPicked: [], mostRejected: [], pickRate: [] },
    drafters,
  };
}

const ONE_SEASON = draftStats(
  [mon('Pikachu', { times: 1 })],
  [mon('Ditto', { rejections: 3 })],
  [drafter('alice', 1, 45), drafter('bob', 12, 34 * MINUTE, { mine: true }), drafter('carol', 9, 2 * HOUR + 5 * MINUTE)]);
const EVERY_SEASON = draftStats(
  [mon('Pikachu', { times: 2 }), mon('Gengar', { times: 1 })],
  [mon('Ditto', { rejections: 3 })],
  [drafter('bob', 30, 20 * MINUTE)]);

function answer(path) {
  const url = new URL(path, 'http://localhost');
  if (url.pathname === '/api/seasons') return SEASONS;
  return url.searchParams.get('season') === ALL ? EVERY_SEASON : ONE_SEASON;
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function draftStatsPage() {
  const page = loadPage();
  page.evaluate('Auth').authFetch = async (path) => ({ ok: true, status: 200, json: async () => answer(path) });
  await page.evaluate('ensureDraftStats()');
  return page;
}

async function chooseSeason(page, value) {
  const select = page.document.getElementById(SEASON_FILTER);
  select.value = value;
  page.fire(select, 'change');
  await settled();
}

function rows(page, title) {
  const card = page.document.querySelectorAll('.dstat-card')
    .find((c) => c.querySelector('.label').textContent === title);
  return card.querySelectorAll('.dstat-row').map((row) => ({
    name: row.querySelector('.dstat-name').textContent,
    value: row.querySelector('.dstat-value')?.textContent ?? null,
  }));
}

test('one season lists instant picks with no count', async () => {
  const page = await draftStatsPage();

  assert.deepEqual(rows(page, INSTANT_PICKS), [{ name: 'Pikachu', value: null }]);
});

test('every season counts how many times each mon was an instant pick', async () => {
  const page = await draftStatsPage();

  await chooseSeason(page, ALL);

  assert.deepEqual(rows(page, INSTANT_PICKS), [{ name: 'Pikachu', value: '×2' }, { name: 'Gengar', value: '×1' }]);
});

test('put me in coach shows its rejection count', async () => {
  const page = await draftStatsPage();

  await chooseSeason(page, ALL);

  assert.deepEqual(rows(page, PUT_ME_IN_COACH), [{ name: 'Ditto', value: '×3' }]);
});

function speedCard(page) {
  return page.document.querySelectorAll('.dstat-card')
    .find((c) => c.querySelector('.label').textContent === DRAFTERS);
}

function speedRows(page) {
  return speedCard(page).querySelectorAll('.dstat-row').map((row) => ({
    rank: row.querySelector('.dstat-rank').textContent,
    name: row.querySelector('.dstat-name').textContent,
    turns: row.querySelector('.dstat-drafter').textContent,
    value: row.querySelector('.dstat-value').textContent,
    mine: row.classList.contains('tier-entry--mine'),
  }));
}

function orderButton(page, label) {
  return speedCard(page).querySelector('.dstat-order').querySelectorAll('button').find((b) => b.textContent === label);
}

test('drafters rank fastest first with their turn count and median time', async () => {
  const page = await draftStatsPage();

  assert.deepEqual(speedRows(page), [
    { rank: '1', name: 'alice', turns: '1 turn', value: '45s', mine: false },
    { rank: '2', name: 'bob', turns: '12 turns', value: '34m', mine: true },
    { rank: '3', name: 'carol', turns: '9 turns', value: '2h 05m', mine: false },
  ]);
  assert.equal(orderButton(page, 'Fastest').getAttribute('aria-pressed'), 'true');
});

test('the order toggle puts the slowest drafter on top', async () => {
  const page = await draftStatsPage();

  page.fire(orderButton(page, 'Slowest'), 'click');

  assert.deepEqual(speedRows(page).map((r) => [r.rank, r.name]), [['3', 'carol'], ['2', 'bob'], ['1', 'alice']]);
  assert.equal(orderButton(page, 'Slowest').getAttribute('aria-pressed'), 'true');
  assert.equal(orderButton(page, 'Fastest').getAttribute('aria-pressed'), 'false');
});

test('the chosen order holds across a season change', async () => {
  const page = await draftStatsPage();
  page.fire(orderButton(page, 'Slowest'), 'click');

  await chooseSeason(page, ALL);

  assert.deepEqual(speedRows(page).map((r) => r.name), ['bob']);
  assert.equal(orderButton(page, 'Slowest').getAttribute('aria-pressed'), 'true');
});

test('a season with no pick times says so instead of listing drafters', async () => {
  const page = loadPage();
  page.evaluate('Auth').authFetch = async (path) => ({
    ok: true, status: 200,
    json: async () => (new URL(path, 'http://localhost').pathname === '/api/seasons' ? SEASONS : draftStats([], [])),
  });
  await page.evaluate('ensureDraftStats()');

  assert.equal(speedCard(page).querySelectorAll('.dstat-row').length, 0);
  assert.match(speedCard(page).textContent, /No pick times recorded/);
});
