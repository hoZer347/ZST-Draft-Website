'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const LIST = '/api/admin/pokedex';
const MONS = [
  { id: 1, name: 'Gengar', tier: 'A', sprite: 'gengar', dex: 94, drafted: true },
  { id: 2, name: 'Lapras', tier: 'B', sprite: 'lapras', dex: 131, drafted: false },
  { id: 3, name: 'M-Darkrai', tier: 'Untiered', sprite: 'darkraimega', dex: 491, drafted: false },
  { id: 4, name: 'Mewtwo', tier: 'X', sprite: 'mewtwo', dex: 150, drafted: false },
];

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function tiersPage({ admin = true, impersonating = false, visitor = false, saved = true } = {}) {
  const page = loadPage();
  const requests = [];
  const state = { saved, mons: MONS.map((m) => ({ ...m })) };
  const auth = page.evaluate('Auth');
  auth.user = () => ({ username: 'admin', isAdmin: admin });
  auth.impersonator = () => (impersonating ? { username: 'admin' } : null);
  auth.isVisitor = () => visitor;
  auth.authFetch = async (path, init = {}) => {
    requests.push({ method: init.method ?? 'GET', path, body: init.body ? JSON.parse(init.body) : null });
    if (path === LIST) return { ok: true, status: 200, json: async () => state.mons };
    const edit = /^\/api\/admin\/pokedex\/(\d+)$/.exec(path);
    if (edit && init.method === 'PUT') {
      if (!state.saved) return { ok: false, status: 409, json: async () => ({ error: 'Drafted this season' }) };
      const mon = state.mons.find((m) => m.id === Number(edit[1]));
      return { ok: true, status: 200, json: async () => ({ ...mon, tier: JSON.parse(init.body).tier }) };
    }
    return { ok: true, status: 200, json: async () => [] };
  };
  page.evaluate('syncTiersTab()');
  page.evaluate("showView('tiers')");
  await settled();
  const $ = (id) => page.document.getElementById(id);
  return { page, requests, state, $ };
}

const rows = ({ $ }) => $('tiers-list').querySelectorAll('li');
const row = (view, name) => rows(view).find((li) => li.querySelector('.tiers-name')?.textContent === name);
const button = (li, tier) => li.querySelectorAll('button').find((b) => b.dataset.tier === tier);
const pressed = (li) => li.querySelectorAll('button').filter((b) => b.getAttribute('aria-pressed') === 'true').map((b) => b.dataset.tier);
const visible = (view) => rows(view).filter((li) => !li.hidden).map((li) => li.querySelector('.tiers-name').textContent);
const tab = ({ page }) => page.document.querySelector('.tab[data-view="tiers"]');

async function search(view, text) {
  const box = view.$('tiers-search');
  box.value = text;
  view.page.fire(box, 'input');
}

async function choose(view, name, tier) {
  view.page.fire(view.$('tiers-list'), 'click', { target: button(row(view, name), tier) });
  await settled();
}

test('an admin sees the Tiers tab and every mon in it', async () => {
  const view = await tiersPage();

  assert.equal(tab(view).hidden, false);
  assert.equal(view.$('view-tiers').hidden, false);
  assert.deepEqual(visible(view), ['Gengar', 'Lapras', 'M-Darkrai', 'Mewtwo']);
  assert.deepEqual(view.requests.filter((r) => r.path === LIST).length, 1);
});

test('the tab is hidden from a coach, and a saved Tiers tab opens the draft', async () => {
  const view = await tiersPage({ admin: false });

  assert.equal(tab(view).hidden, true);
  assert.equal(view.$('view-tiers').hidden, true);
  assert.equal(view.$('view-draft').hidden, false);
  assert.equal(view.requests.some((r) => r.path === LIST), false);
});

test('the tab is hidden while an admin views as someone else', async () => {
  const view = await tiersPage({ impersonating: true });

  assert.equal(tab(view).hidden, true);
  assert.equal(view.requests.some((r) => r.path === LIST), false);
});

test('the tab is hidden from a visitor', async () => {
  const view = await tiersPage({ visitor: true });

  assert.equal(tab(view).hidden, true);
});

test('each row wears its tier colour, only for pool tiers', async () => {
  const view = await tiersPage();

  assert.equal(row(view, 'Gengar').className, 'tiers-row tier-entry tier--A');
  assert.equal(row(view, 'Lapras').className, 'tiers-row tier-entry tier--B');
  assert.equal(row(view, 'M-Darkrai').className, 'tiers-row tier-entry');
  assert.equal(row(view, 'Mewtwo').className, 'tiers-row tier-entry');
});

test('the current tier is the pressed choice, X leads S, untiered shown as ?', async () => {
  const view = await tiersPage();

  assert.deepEqual(pressed(row(view, 'Lapras')), ['B']);
  assert.deepEqual(pressed(row(view, 'M-Darkrai')), ['Untiered']);
  assert.deepEqual(row(view, 'Lapras').querySelectorAll('button').map((b) => b.textContent),
    ['X', 'S', 'A', 'B', 'C', 'Z', '?']);
});

test('a drafted mon cannot be moved out of the pool', async () => {
  const view = await tiersPage();
  const gengar = row(view, 'Gengar');

  assert.deepEqual(gengar.querySelectorAll('button').filter((b) => b.disabled).map((b) => b.dataset.tier),
    ['X', 'Z', 'Untiered']);
  await choose(view, 'Gengar', 'X');
  assert.equal(view.requests.some((r) => r.method === 'PUT'), false);
});

test('search filters by name as you type, without rebuilding rows', async () => {
  const view = await tiersPage();
  const before = rows(view);

  await search(view, 'MEW');
  assert.deepEqual(visible(view), ['Mewtwo']);
  await search(view, 'ar');
  assert.deepEqual(visible(view), ['Gengar', 'M-Darkrai']);
  await search(view, '');
  assert.deepEqual(visible(view), ['Gengar', 'Lapras', 'M-Darkrai', 'Mewtwo']);
  assert.deepEqual(rows(view), before);
});

test('comma separated entries list a mon matching any of them', async () => {
  const view = await tiersPage();

  await search(view, 'mew, LAP');
  assert.deepEqual(visible(view), ['Lapras', 'Mewtwo']);
  await search(view, 'm-dark,');
  assert.deepEqual(visible(view), ['M-Darkrai']);
  await search(view, 'mdark ,, zzz');
  assert.deepEqual(visible(view), ['M-Darkrai']);
  await search(view, ' , ');
  assert.deepEqual(visible(view), ['Gengar', 'Lapras', 'M-Darkrai', 'Mewtwo']);
});

test('choosing a tier saves it and repaints the row', async () => {
  const view = await tiersPage();

  await choose(view, 'Lapras', 'S');

  assert.deepEqual(view.requests.filter((r) => r.method === 'PUT'),
    [{ method: 'PUT', path: '/api/admin/pokedex/2', body: { tier: 'S' } }]);
  assert.equal(row(view, 'Lapras').className, 'tiers-row tier-entry tier--S');
  assert.deepEqual(pressed(row(view, 'Lapras')), ['S']);
});

test('banning a mon drops its colour', async () => {
  const view = await tiersPage();

  await choose(view, 'Lapras', 'X');

  assert.equal(row(view, 'Lapras').className, 'tiers-row tier-entry');
  assert.deepEqual(pressed(row(view, 'Lapras')), ['X']);
});

test('choosing the tier a mon already has sends nothing', async () => {
  const view = await tiersPage();

  await choose(view, 'Lapras', 'B');

  assert.equal(view.requests.some((r) => r.method === 'PUT'), false);
});

test('a refused edit keeps the old tier', async () => {
  const view = await tiersPage({ saved: false });

  await choose(view, 'Lapras', 'S');

  assert.equal(row(view, 'Lapras').className, 'tiers-row tier-entry tier--B');
  assert.deepEqual(pressed(row(view, 'Lapras')), ['B']);
});

test('a saved edit makes the tier list refetch the pool', async () => {
  const view = await tiersPage();
  view.page.evaluate("poolCache = [{ name: 'Lapras', tier: 'B' }]");

  await choose(view, 'Lapras', 'S');

  assert.equal(view.page.evaluate('poolCache'), null);
});

test('reopening the tab keeps the loaded rows', async () => {
  const view = await tiersPage();

  view.page.evaluate("showView('draft')");
  view.page.evaluate("showView('tiers')");
  await settled();

  assert.equal(view.requests.filter((r) => r.path === LIST).length, 1);
});

test('slot counting reads the drafted slot, not the season tier', async () => {
  const view = await tiersPage();
  view.page.evaluate(`renderTurn(true, {
    state: 'Running', current: {}, offered: [], onClockTeamId: 1, teams: [],
    tierRules: ['S', 'A', 'B', 'C'].map((tier) => ({ tier, slotsPerTeam: 1 })),
    picks: [{ teamId: 1, tier: 'S', slot: 'A' }, { teamId: 1, tier: 'B' }],
  })`);

  const open = view.page.evaluate('el.tiers').children.filter((b) => !b.disabled).map((b) => b.className);
  assert.deepEqual(open, ['tier tier--S', 'tier tier--C']);
});
