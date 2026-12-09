'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const LEFTOVERS_SPRITE = 242;
const ICON_SIZE = 24;
const ICON_COLUMNS = 16;

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];

const DEX = [{ id: 1, name: 'Lapras', tier: 'B', sprite: 'lapras', dex: 131, drafted: false, frozen: false }];

const CURRENT_BANS = {
  editable: true,
  moves: [
    { id: 'swagger', name: 'Swagger', banned: true, defaultBanned: true },
    { id: 'thunderbolt', name: 'Thunderbolt', banned: false, defaultBanned: false },
  ],
  items: [
    { id: 'firegem', name: 'Fire Gem', banned: true, defaultBanned: true, sprite: null },
    { id: 'leftovers', name: 'Leftovers', banned: false, defaultBanned: false, sprite: LEFTOVERS_SPRITE },
  ],
};
const PAST_BANS = {
  editable: false,
  moves: [{ id: 'hiddenpower', name: 'Hidden Power', banned: true, defaultBanned: true }],
  items: [],
};

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function bansPage({ pastEditable = false } = {}) {
  const page = loadPage();
  const requests = [];
  const auth = page.evaluate('Auth');
  auth.user = () => ({ username: 'admin', isAdmin: true });
  auth.authFetch = async (path, init = {}) => {
    const method = init.method ?? 'GET';
    requests.push({ method, path, body: init.body ? JSON.parse(init.body) : null });
    const { pathname, search } = new URL(path, 'http://localhost');
    const reply = (body) => ({ ok: true, status: 200, json: async () => body });
    if (pathname === '/api/seasons') return reply(SEASONS);
    if (pathname === '/api/tier-shifts') return reply({ season: SEASONS[0], previous: null, shifts: [] });
    if (pathname === '/api/admin/pokedex') return reply(DEX);
    if (pathname === '/api/admin/bans') return reply(search === `?season=${PAST_LEAGUE}` ? { ...PAST_BANS, editable: pastEditable } : CURRENT_BANS);
    const edit = /^\/api\/admin\/bans\/(move|item)\/([a-z0-9]+)$/.exec(pathname);
    if (edit && method === 'PUT') {
      const all = [...CURRENT_BANS.moves, ...CURRENT_BANS.items, ...PAST_BANS.moves];
      return reply({ ...all.find((e) => e.id === edit[2]), banned: JSON.parse(init.body).banned });
    }
    return reply([]);
  };
  page.evaluate('syncAdminTabs()');
  await page.evaluate('resolveLeague()');
  page.evaluate("showView('tiers')");
  await settled();
  return { page, requests, $: (id) => page.document.getElementById(id) };
}

async function setMode(view, mode) {
  const button = view.$('tiers-mode').querySelectorAll('button').find((b) => b.dataset.mode === mode);
  view.page.fire(view.$('tiers-mode'), 'click', { target: button });
  await settled();
}

const openBans = (view) => setMode(view, 'bans');

const cards = ({ $ }) => $('bans-body').querySelectorAll('.bans-col').map((col) => [
  col.querySelector('.label').textContent,
  col.querySelectorAll('li').map((r) => r.querySelector('.tiers-name').textContent),
]);
const row = ({ $ }, name) => $('bans-body').querySelectorAll('li')
  .find((r) => r.querySelector('.tiers-name').textContent === name);
const choice = (r, label) => r.querySelectorAll('button').find((b) => b.textContent === label);
const pressed = (r) => r.querySelectorAll('button').filter((b) => b.getAttribute('aria-pressed') === 'true').map((b) => b.textContent);
const visible = ({ $ }) => $('bans-body').querySelectorAll('li').filter((r) => !r.hidden)
  .map((r) => r.querySelector('.tiers-name').textContent);
const banFetches = ({ requests }) => requests.filter((r) => r.method === 'GET' && r.path.startsWith('/api/admin/bans')).map((r) => r.path);

async function choose(view, name, label) {
  choice(row(view, name), label).onclick();
  await settled();
}

test('the Tiering tab opens on its Pokemon, with Moves / Items a click away', async () => {
  const view = await bansPage();

  assert.equal(view.$('tiers-list').hidden, false);
  assert.equal(view.$('tiers-filter').hidden, false);
  assert.equal(view.$('bans-body').hidden, true);
  assert.deepEqual(banFetches(view), []);

  await openBans(view);

  assert.equal(view.$('tiers-list').hidden, true);
  assert.equal(view.$('tiers-filter').hidden, true);
  assert.equal(view.$('bans-body').hidden, false);
  assert.deepEqual(banFetches(view), ['/api/admin/bans']);
});

test('switching back to Pokemon shows the tier list again without refetching the bans', async () => {
  const view = await bansPage();
  await openBans(view);
  await setMode(view, 'mons');

  assert.equal(view.$('tiers-list').hidden, false);
  assert.equal(view.$('bans-body').hidden, true);
  await openBans(view);
  assert.deepEqual(banFetches(view), ['/api/admin/bans']);
});

test('Tier Shifts carries no Moves / Items controls', async () => {
  const view = await bansPage();
  view.page.evaluate("showView('tiershifts')");
  await settled();

  assert.equal(view.$('tiershifts-mode'), null);
  assert.equal(view.$('bans-pane'), null);
  assert.equal(view.$('bans-search'), null);
  assert.equal(view.$('view-tiershifts').querySelector('#bans-body'), null);
  assert.equal(view.$('view-tiers').querySelector('#bans-body'), view.$('bans-body'));
  assert.deepEqual(banFetches(view), []);
});

test('moves and items list in their own columns, each marked legal or banned', async () => {
  const view = await bansPage();
  await openBans(view);

  assert.deepEqual(cards(view), [['Moves', ['Swagger', 'Thunderbolt']], ['Items', ['Fire Gem', 'Leftovers']]]);
  assert.deepEqual(pressed(row(view, 'Swagger')), ['Banned']);
  assert.deepEqual(pressed(row(view, 'Thunderbolt')), ['Legal']);
  assert.deepEqual(pressed(row(view, 'Fire Gem')), ['Banned']);
});

test('rows use the Tiering list look', async () => {
  const view = await bansPage();
  await openBans(view);

  assert.ok(view.$('bans-body').querySelectorAll('ul').every((ul) => ul.className === 'tiers-list'));
  assert.equal(row(view, 'Swagger').className, 'tiers-row tier-entry');
  assert.equal(row(view, 'Swagger').querySelector('.tiers-seg').querySelectorAll('button').length, 2);
});

test('an item shows its icon from the item sheet and a move shows none', async () => {
  const view = await bansPage();
  await openBans(view);

  const icon = row(view, 'Leftovers').querySelector('.ban-icon');
  const x = (LEFTOVERS_SPRITE % ICON_COLUMNS) * ICON_SIZE;
  const y = Math.floor(LEFTOVERS_SPRITE / ICON_COLUMNS) * ICON_SIZE;
  assert.equal(icon.style.backgroundPosition, `-${x}px -${y}px`);
  assert.match(icon.style.backgroundImage, /itemicons-sheet\.png/);
  assert.equal(row(view, 'Swagger').querySelector('.ban-icon'), null);
});

test('banning a legal move saves it for the season and repaints the row', async () => {
  const view = await bansPage();
  await openBans(view);

  await choose(view, 'Thunderbolt', 'Banned');

  assert.deepEqual(view.requests.filter((r) => r.method === 'PUT'),
    [{ method: 'PUT', path: '/api/admin/bans/move/thunderbolt', body: { banned: true } }]);
  assert.deepEqual(pressed(row(view, 'Thunderbolt')), ['Banned']);
});

test('lifting an item ban saves it and repaints the row', async () => {
  const view = await bansPage();
  await openBans(view);

  await choose(view, 'Fire Gem', 'Legal');

  assert.deepEqual(view.requests.filter((r) => r.method === 'PUT'),
    [{ method: 'PUT', path: '/api/admin/bans/item/firegem', body: { banned: false } }]);
  assert.deepEqual(pressed(row(view, 'Fire Gem')), ['Legal']);
});

test('choosing the state a row already has saves nothing', async () => {
  const view = await bansPage();
  await openBans(view);

  await choose(view, 'Swagger', 'Banned');

  assert.equal(view.requests.some((r) => r.method === 'PUT'), false);
});

test('a season that cannot be edited shows its bans with every control disabled', async () => {
  const view = await bansPage();
  await openBans(view);
  view.page.evaluate('el.app.hidden = false');
  view.page.history.navigate('#ZST 4');
  await settled();

  assert.deepEqual(cards(view), [['Moves', ['Hidden Power']], ['Items', []]]);
  assert.ok(row(view, 'Hidden Power').querySelectorAll('button').every((b) => b.disabled));
  await choose(view, 'Hidden Power', 'Legal');
  assert.equal(view.requests.some((r) => r.method === 'PUT'), false);
});

test('changing the URL season reloads the open Moves / Items list for that season', async () => {
  const view = await bansPage();
  await openBans(view);

  view.page.evaluate('el.app.hidden = false');
  view.page.history.navigate('#ZST 4');
  await settled();

  assert.deepEqual(banFetches(view), ['/api/admin/bans', `/api/admin/bans?season=${PAST_LEAGUE}`]);
  assert.deepEqual(cards(view), [['Moves', ['Hidden Power']], ['Items', []]]);
});

test('an edit with a past season selected is sent for that season', async () => {
  const view = await bansPage({ pastEditable: true });
  view.page.evaluate('el.app.hidden = false');
  view.page.history.navigate('#ZST 4');
  await settled();
  await openBans(view);

  await choose(view, 'Hidden Power', 'Legal');

  assert.deepEqual(view.requests.filter((r) => r.method === 'PUT').map((r) => r.path),
    [`/api/admin/bans/move/hiddenpower?season=${PAST_LEAGUE}`]);
});

test('the Tiering search box narrows both lists', async () => {
  const view = await bansPage();
  await openBans(view);

  const box = view.$('tiers-search');
  box.value = 'gem';
  view.page.fire(box, 'input');

  assert.deepEqual(visible(view), ['Fire Gem']);
});
