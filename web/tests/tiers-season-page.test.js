'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const LIVE_DRAFT = 1;
const LIST = '/api/admin/pokedex';
const PAST_QUERY = `?season=${PAST_LEAGUE}`;

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];
const DRAFTS = [
  { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'NotStarted' },
  { id: 2, leagueId: PAST_LEAGUE, league: 'ZST 4', state: 'Complete' },
];

function mon(id, name, tier) {
  return { id, name, tier, sprite: name.toLowerCase(), dex: 1, drafted: false, frozen: false };
}

const DEX = {
  '': [mon(1, 'M-Golisopod', 'S'), mon(2, 'Lapras', 'B')],
  [PAST_QUERY]: [mon(11, 'M-Golisopod', 'S'), mon(12, 'Lapras', 'C')],
};

const settled = () => new Promise((resolve) => setImmediate(resolve));

function answer(pathname, search) {
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname.startsWith('/api/drafts/')) return { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, state: 'NotStarted', teams: [], picks: [], order: [] };
  if (pathname === LIST) return DEX[search];
  return [];
}

async function seasonPage() {
  const page = loadPage();
  const requests = [];
  const held = new Map();
  const auth = page.evaluate('Auth');
  auth.user = () => ({ username: 'admin', isAdmin: true });
  auth.impersonator = () => null;
  auth.isVisitor = () => false;
  auth.authFetch = (path, init = {}) => {
    const method = init.method ?? 'GET';
    requests.push({ method, path, body: init.body ? JSON.parse(init.body) : null });
    const { pathname, search } = new URL(path, 'http://localhost');
    const edit = /^\/api\/admin\/pokedex\/(\d+)$/.exec(pathname);
    const json = edit && method === 'PUT'
      ? async () => ({ ...Object.values(DEX).flat().find((m) => m.id === Number(edit[1])), tier: JSON.parse(init.body).tier })
      : async () => answer(pathname, search);
    const reply = { ok: true, status: 200, json };
    if (!held.has(path)) return Promise.resolve(reply);
    return new Promise((resolve) => held.get(path).push(() => resolve(reply)));
  };
  page.evaluate('syncAdminTabs()');
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  const hold = (path) => held.set(path, []);
  const release = async (path) => {
    for (const resolve of held.get(path)) resolve();
    held.delete(path);
    await settled();
  };
  return { page, requests, hold, release, $: (id) => page.document.getElementById(id) };
}

async function openTiers(view) {
  view.page.evaluate("showView('tiers')");
  await settled();
}

// The season the address names, as a visitor typing its fragment: a league id
// by its name, 'current' as no fragment.
async function visitSeason({ page }, value) {
  const name = SEASONS.find((s) => String(s.id) === value)?.name;
  page.evaluate('el.app.hidden = false');
  page.history.navigate(name ? `#${name}` : '#');
  await settled();
}

const lists = ({ requests }) => requests.filter((r) => r.method === 'GET' && r.path.startsWith(LIST)).map((r) => r.path);
const puts = ({ requests }) => requests.filter((r) => r.method === 'PUT').map((r) => r.path);
const row = ({ $ }, name) => $('tiers-list').querySelectorAll('li')
  .find((li) => li.querySelector('.tiers-name')?.textContent === name);
const pressed = (li) => li.querySelectorAll('button').filter((b) => b.getAttribute('aria-pressed') === 'true').map((b) => b.dataset.tier);

async function choose(view, name, tier) {
  const target = row(view, name).querySelectorAll('button').find((b) => b.dataset.tier === tier);
  view.page.fire(view.$('tiers-list'), 'click', { target });
  await settled();
}

test('the Tiering tab opens on the current season by default', async () => {
  const view = await seasonPage();

  await openTiers(view);

  assert.deepEqual(lists(view), [LIST]);
  assert.deepEqual(pressed(row(view, 'Lapras')), ['B']);
});

test('the Tiering tab opens on the season the header already holds', async () => {
  const view = await seasonPage();
  await visitSeason(view, String(PAST_LEAGUE));

  await openTiers(view);

  assert.deepEqual(lists(view), [`${LIST}${PAST_QUERY}`]);
  assert.deepEqual(pressed(row(view, 'Lapras')), ['C']);
});

test('picking a past season in the header reloads the open Tiering tab with that season', async () => {
  const view = await seasonPage();
  await openTiers(view);

  await visitSeason(view, String(PAST_LEAGUE));

  assert.deepEqual(lists(view), [LIST, `${LIST}${PAST_QUERY}`]);
  assert.deepEqual(pressed(row(view, 'Lapras')), ['C']);
});

test('an edit with a past season selected is sent for that season', async () => {
  const view = await seasonPage();
  await visitSeason(view, String(PAST_LEAGUE));
  await openTiers(view);

  await choose(view, 'M-Golisopod', 'Untiered');

  assert.deepEqual(puts(view), [`${LIST}/11${PAST_QUERY}`]);
  assert.deepEqual(pressed(row(view, 'M-Golisopod')), ['Untiered']);
});

test('an edit on the current season names no season', async () => {
  const view = await seasonPage();
  await openTiers(view);

  await choose(view, 'M-Golisopod', 'Untiered');

  assert.deepEqual(puts(view), [`${LIST}/1`]);
});

test('a slow listing for an earlier season pick never replaces the newer one', async () => {
  const view = await seasonPage();
  view.hold(LIST);
  await openTiers(view);

  await visitSeason(view, String(PAST_LEAGUE));
  await view.release(LIST);

  assert.deepEqual(pressed(row(view, 'Lapras')), ['C']);
});

test('a header season change while another tab is open leaves the Tiering listing alone', async () => {
  const view = await seasonPage();

  await visitSeason(view, String(PAST_LEAGUE));

  assert.deepEqual(lists(view), []);
});

test('a tier edit announced by the hub makes the open tier list fetch its pool again', async () => {
  const view = await seasonPage();
  view.page.evaluate("showView('tierlist')");
  await settled();
  const pools = () => view.requests.filter((r) => r.path.startsWith('/api/pool')).length;
  const before = pools();

  view.page.evaluate('poolChanged()');
  await settled();

  assert.equal(pools(), before + 1);
});
