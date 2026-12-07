'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const EMPTY_LEAGUE = 30;
const LIVE_DRAFT = 1;

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
  { id: EMPTY_LEAGUE, name: 'ZST 0', current: false },
];
const DRAFTS = [{ id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'NotStarted' }];
const LIVE = {
  id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, state: 'NotStarted', current: true, pickNumber: 1, totalPicks: 4,
  onClockTeamId: null, myTeamId: null, picksUntilMyTurn: null, isAdmin: true, ready: [], myReady: false,
  canReady: false, weeks: 8, scheduledWeeks: 8, pickTimerSeconds: 3600, secondsRemaining: null,
  tierRules: [], order: [], offered: [], skips: [], teams: [], picks: [],
};

function mon(id, name, tier, owner = null) {
  return {
    id, name, dexNumber: id, sprite: name.toLowerCase(), tier, hp: 80, atk: 80, def: 80, spAtk: 80, spDef: 80,
    speed: 80, bst: 480, type1: 'Normal', type2: null, ability1: null, ability2: null, hiddenAbility: null,
    drafted: owner != null, ownerTeamId: owner == null ? null : 1, owner,
  };
}

const CURRENT_POOL = [mon(1, 'Gengar', 'S'), mon(2, 'Eevee', 'B')];
const PAST_POOL = [mon(3, 'Mew', 'A', 'first'), mon(4, 'Gengar', 'C')];
const POOLS = {
  '': CURRENT_POOL,
  [`?season=${PAST_LEAGUE}`]: PAST_POOL,
  [`?season=${EMPTY_LEAGUE}`]: [],
};

function answer(path) {
  const { pathname, search } = new URL(path, 'http://localhost');
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return LIVE;
  if (pathname === '/api/pool') return POOLS[search];
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function tierListPage() {
  const page = loadPage();
  const fetched = [];
  const held = new Map();
  const auth = page.evaluate('Auth');
  auth.user = () => null;
  auth.authFetch = (path) => {
    fetched.push(path);
    const reply = { ok: true, status: 200, json: async () => answer(path) };
    if (!held.has(path)) return Promise.resolve(reply);
    return new Promise((resolve) => held.get(path).push(() => resolve(reply)));
  };
  await page.evaluate('resolveLeague()');
  page.evaluate("showView('tierlist')");
  await settled();
  const hold = (path) => held.set(path, []);
  const release = async (path) => {
    for (const resolve of held.get(path)) resolve();
    held.delete(path);
    await settled();
  };
  return { page, fetched, hold, release, $: (id) => page.document.getElementById(id) };
}

// The season the address names, as a visitor typing its fragment; null for none.
async function visitSeason({ page }, name) {
  page.evaluate('el.app.hidden = false');
  page.history.navigate(name ? `#${name}` : '#');
  await settled();
}

const cards = ({ $ }) => $('tl-body').querySelectorAll('.tl-mon').map((card) => [
  card.querySelector('.tl-mon-name').textContent,
  card.className,
  card.querySelector('.tl-mon-owner')?.textContent ?? null,
]);
const poolFetches = ({ fetched }) => fetched.filter((path) => path.startsWith('/api/pool'));

test('the Tier list has no season selector', async () => {
  const view = await tierListPage();

  assert.equal(view.$('tierlist-filter-season'), null);
  assert.equal(view.$('view-tierlist').querySelectorAll('select').some((s) => /season/.test(s.id)), false);
});

test('the Tier list opens on the current season\'s pool', async () => {
  const view = await tierListPage();

  assert.deepEqual(poolFetches(view), ['/api/pool']);
  assert.deepEqual(cards(view), [['Gengar', 'tl-mon tl-mon--S', null], ['Eevee', 'tl-mon tl-mon--B', null]]);
});

test('a past season shows its own pool, tiers and owners', async () => {
  const view = await tierListPage();

  await visitSeason(view, 'ZST 4');

  assert.deepEqual(poolFetches(view), ['/api/pool', `/api/pool?season=${PAST_LEAGUE}`]);
  assert.deepEqual(cards(view), [['Mew', 'tl-mon tl-mon--A taken', 'first'], ['Gengar', 'tl-mon tl-mon--C', null]]);
  assert.equal(view.$('tl-count').textContent, '2 of 2 shown');
});

test('going back to a season already seen reuses its pool', async () => {
  const view = await tierListPage();
  await visitSeason(view, 'ZST 4');

  await visitSeason(view, null);

  assert.equal(poolFetches(view).length, 2);
  assert.deepEqual(cards(view).map(([name]) => name), ['Gengar', 'Eevee']);
});

test('a season without a pool says so instead of showing another season\'s', async () => {
  const view = await tierListPage();

  await visitSeason(view, 'ZST 0');

  assert.deepEqual(cards(view), []);
  assert.equal(view.$('tl-body').textContent, 'This season has no tier list.');
  assert.equal(view.$('tl-count').textContent, '');
});

test('a slow reply for an earlier choice does not replace the later one', async () => {
  const view = await tierListPage();
  view.hold(`/api/pool?season=${PAST_LEAGUE}`);
  await visitSeason(view, 'ZST 4');

  await visitSeason(view, null);
  await view.release(`/api/pool?season=${PAST_LEAGUE}`);

  assert.equal(view.page.evaluate('viewSeason'), 'current');
  assert.deepEqual(cards(view).map(([name]) => name), ['Gengar', 'Eevee']);
});

test('the Tier list opened after a season change shows that season', async () => {
  const view = await tierListPage();
  view.page.evaluate("showView('draft')");
  await visitSeason(view, 'ZST 4');

  view.page.evaluate("showView('tierlist')");
  await settled();

  assert.deepEqual(cards(view).map(([name]) => name), ['Mew', 'Gengar']);
});

test('signing out puts the Tier list back on the current season and drops its pools', async () => {
  const view = await tierListPage();
  await visitSeason(view, 'ZST 4');

  view.page.evaluate('signedOut()');
  await view.page.evaluate('ensureTierList()');
  await settled();

  assert.equal(view.page.evaluate('viewSeason'), 'current');
  assert.deepEqual(poolFetches(view), ['/api/pool', `/api/pool?season=${PAST_LEAGUE}`, '/api/pool']);
});
