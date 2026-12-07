'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const LIVE_DRAFT = 1;
const SEASON_FILTER = 'tierlist-filter-season';
const SHIFTS_BODY = 'tiershifts-body';
const UP_ARROW = '▲';
const DOWN_ARROW = '▼';
const ADDED_MARK = '+';

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];
const DRAFTS = [{ id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'NotStarted' }];

function shift(from, to, change) {
  return { from, to, change };
}

function mon(id, name, tier, moved = null) {
  return {
    id, name, dexNumber: id, sprite: name.toLowerCase(), tier, hp: 80, atk: 80, def: 80, spAtk: 80, spDef: 80,
    speed: 80, bst: 480, type1: 'Normal', type2: null, ability1: null, ability2: null, hiddenAbility: null,
    drafted: false, ownerTeamId: null, owner: null, shift: moved,
  };
}

const CURRENT_POOL = [
  mon(1, 'Gengar', 'S', shift('A', 'S', 'up')),
  mon(2, 'Snorlax', 'B', shift('S', 'B', 'down')),
  mon(3, 'Zekrom', 'A', shift(null, 'A', 'added')),
  mon(4, 'Eevee', 'B'),
];
const PAST_POOL = [mon(5, 'Eevee', 'B', shift('C', 'B', 'up')), mon(6, 'Gengar', 'A')];

const CURRENT_SHIFTS = {
  season: { id: CURRENT_LEAGUE, name: 'ZST 5' },
  previous: { id: PAST_LEAGUE, name: 'ZST 4' },
  shifts: [
    { name: 'Gengar', sprite: 'gengar', dexNumber: 1, from: 'A', to: 'S', change: 'up' },
    { name: 'Snorlax', sprite: 'snorlax', dexNumber: 2, from: 'S', to: 'B', change: 'down' },
    { name: 'Zekrom', sprite: 'zekrom', dexNumber: 3, from: null, to: 'A', change: 'added' },
    { name: 'Mew', sprite: 'mew', dexNumber: 7, from: 'S', to: null, change: 'removed' },
  ],
};

function answer(path) {
  const { pathname, search } = new URL(path, 'http://localhost');
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, state: 'NotStarted', teams: [], picks: [], order: [] };
  if (pathname === '/api/pool') return search === '' ? CURRENT_POOL : PAST_POOL;
  if (pathname === '/api/tier-shifts') return CURRENT_SHIFTS;
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function tierListPage() {
  const page = loadPage();
  const fetched = [];
  const auth = page.evaluate('Auth');
  auth.user = () => null;
  auth.authFetch = (path) => {
    fetched.push(path);
    return Promise.resolve({ ok: true, status: 200, json: async () => answer(path) });
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  page.evaluate("showView('tierlist')");
  await settled();
  return { page, fetched, $: (id) => page.document.getElementById(id) };
}

const card = ({ page }, name) => page.document.getElementById('tl-body').querySelectorAll('.tl-mon')
  .find((c) => c.querySelector('.tl-mon-name').textContent === name);
const mark = (view, name) => card(view, name).querySelector('.tl-mon-shift');

test('a mon that rose or dropped shows an arrow that way, its tiers in the label as from → to', async () => {
  const view = await tierListPage();

  const gengar = mark(view, 'Gengar');
  assert.equal(gengar.textContent, UP_ARROW);
  assert.match(gengar.className, /\btl-mon-shift--up\b/);
  assert.equal(gengar.title, 'A → S');
  assert.equal(gengar.getAttribute('aria-label'), 'A → S');
  const snorlax = mark(view, 'Snorlax');
  assert.equal(snorlax.textContent, DOWN_ARROW);
  assert.match(snorlax.className, /\btl-mon-shift--down\b/);
  assert.equal(snorlax.title, 'S → B');
});

test('a mon new to the pool is marked as added, labelled New', async () => {
  const view = await tierListPage();

  const zekrom = mark(view, 'Zekrom');
  assert.equal(zekrom.textContent, ADDED_MARK);
  assert.match(zekrom.className, /\btl-mon-shift--added\b/);
  assert.equal(zekrom.title, 'New');
});

test('a mon whose tier did not change has no mark', async () => {
  const view = await tierListPage();

  assert.ok(card(view, 'Eevee'));
  assert.equal(mark(view, 'Eevee'), null);
});

test('the marks come with the pool, with no request of their own', async () => {
  const view = await tierListPage();

  assert.deepEqual(view.fetched.filter((p) => p.startsWith('/api/pool') || p.startsWith('/api/tier-shifts')), ['/api/pool']);
});

test('a past season marks its own shifts', async () => {
  const view = await tierListPage();
  const select = view.$(SEASON_FILTER);
  select.value = String(PAST_LEAGUE);
  view.page.fire(select, 'change');
  await settled();

  assert.equal(mark(view, 'Eevee').textContent, UP_ARROW);
  assert.equal(mark(view, 'Gengar'), null);
});

test('every mark agrees with the Tier Shifts tab, arrow and all', async () => {
  const view = await tierListPage();
  const marked = Object.fromEntries(view.page.document.getElementById('tl-body').querySelectorAll('.tl-mon')
    .filter((c) => c.querySelector('.tl-mon-shift'))
    .map((c) => [c.querySelector('.tl-mon-name').textContent, c.querySelector('.tl-mon-shift').textContent]));

  view.page.evaluate("showView('tiershifts')");
  await settled();
  const listed = Object.fromEntries(view.$(SHIFTS_BODY).querySelectorAll('.dstat-row')
    .filter((r) => !/\bshift-row--removed\b/.test(r.className))
    .map((r) => [
      r.querySelector('.dstat-name').textContent,
      r.querySelector('.shift-arrow')?.textContent ?? ADDED_MARK,
    ]));

  assert.deepEqual(marked, listed);
});
