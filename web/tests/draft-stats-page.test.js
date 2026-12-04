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

function mon(name, extra) {
  return { name, sprite: name.toLowerCase(), dexNumber: 1, tier: 'A', trainer: 'alice', mine: false, ...extra };
}

function draftStats(instantPicks, putMeInCoach) {
  return {
    leagueId: 1, totalPicks: 4,
    pokemon: { instantPicks, mostRejected: [], putMeInCoach, undraftables: [] },
    tera: { mostPicked: [], mostRejected: [], pickRate: [] },
  };
}

const ONE_SEASON = draftStats([mon('Pikachu', { times: 1 })], [mon('Ditto', { rejections: 3 })]);
const EVERY_SEASON = draftStats(
  [mon('Pikachu', { times: 2 }), mon('Gengar', { times: 1 })],
  [mon('Ditto', { rejections: 3 })]);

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
