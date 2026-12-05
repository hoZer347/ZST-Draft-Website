'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const FIRST_LEAGUE = 30;
const LIVE_DRAFT = 1;
const SEASON_FILTER = 'season-select';
const TIER_LIST_FILTER = 'tierlist-filter-season';
const BODY = 'tiershifts-body';
const UP_ARROW = '▲';
const DOWN_ARROW = '▼';

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
  { id: FIRST_LEAGUE, name: 'ZST 3', current: false },
];

function shift(name, from, to, change) {
  return { name, sprite: name.toLowerCase(), dexNumber: 1, from, to, change };
}

const CURRENT_SHIFTS = {
  season: { id: CURRENT_LEAGUE, name: 'ZST 5' },
  previous: { id: PAST_LEAGUE, name: 'ZST 4' },
  shifts: [
    shift('Gengar', 'A', 'S', 'up'),
    shift('Snorlax', 'S', 'B', 'down'),
    shift('Zekrom', null, 'A', 'added'),
    shift('Mew', 'S', null, 'removed'),
  ],
};
const PAST_SHIFTS = {
  season: { id: PAST_LEAGUE, name: 'ZST 4' },
  previous: { id: FIRST_LEAGUE, name: 'ZST 3' },
  shifts: [shift('Eevee', 'C', 'B', 'up')],
};
const FIRST_SHIFTS = { season: { id: FIRST_LEAGUE, name: 'ZST 3' }, previous: null, shifts: [] };
const DRAFTS = [{ id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'Running' }];
const REPLIES = {
  '': CURRENT_SHIFTS,
  [`?season=${PAST_LEAGUE}`]: PAST_SHIFTS,
  [`?season=${FIRST_LEAGUE}`]: FIRST_SHIFTS,
};

function answer(path, replies) {
  const { pathname, search } = new URL(path, 'http://localhost');
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, state: 'Running', teams: [], picks: [], order: [] };
  if (pathname === '/api/tier-shifts') return replies[search];
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function seasonPage(replies = REPLIES) {
  const page = loadPage();
  const fetched = [];
  const held = new Map();
  const auth = page.evaluate('Auth');
  auth.user = () => null;
  auth.authFetch = (path) => {
    fetched.push(path);
    const reply = { ok: true, status: 200, json: async () => answer(path, replies) };
    if (!held.has(path)) return Promise.resolve(reply);
    return new Promise((resolve) => held.get(path).push(() => resolve(reply)));
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  const hold = (path) => held.set(path, []);
  const release = async (path) => {
    for (const resolve of held.get(path)) resolve();
    held.delete(path);
    await settled();
  };
  return { page, fetched, hold, release, $: (id) => page.document.getElementById(id) };
}

async function tierShiftsPage(replies = REPLIES) {
  const view = await seasonPage(replies);
  view.page.evaluate("showView('tiershifts')");
  await settled();
  return view;
}

async function choose({ page, $ }, id, value) {
  const select = $(id);
  select.value = value;
  page.fire(select, 'change');
  await settled();
}

const groups = ({ $ }) => $(BODY).querySelectorAll('.dstat-card').map((card) => [
  card.querySelector('.label').textContent,
  card.querySelectorAll('.dstat-row').map((row) => row.querySelector('.dstat-name').textContent),
]);
const row = ({ $ }, name) => $(BODY).querySelectorAll('.dstat-row')
  .find((r) => r.querySelector('.dstat-name').textContent === name);
const tiers = (r) => r.querySelector('.shift-tiers').querySelectorAll('.tier-badge')
  .map((badge) => [badge.className, badge.textContent]);
const shiftFetches = ({ fetched }) => fetched.filter((path) => path.startsWith('/api/tier-shifts'));

test('the Tier Shifts tab sits right after the Tier list tab', () => {
  const page = loadPage();

  const views = page.document.getElementById('tabs').querySelectorAll('.tab').map((t) => t.dataset.view);

  assert.equal(views[views.indexOf('tierlist') + 1], 'tiershifts');
});

test('the Tier Shifts tab has no season dropdown of its own', async () => {
  const view = await tierShiftsPage();

  assert.equal(view.$('tiershifts-filter-season'), null);
  assert.equal(view.$('view-tiershifts').querySelector('select'), null);
});

test('the tab opens on the current season, its shifts grouped as rises, drops, additions and removals', async () => {
  const view = await tierShiftsPage();

  assert.deepEqual(shiftFetches(view), ['/api/tier-shifts']);
  assert.deepEqual(groups(view), [
    ['Rises', ['Gengar']],
    ['Drops', ['Snorlax']],
    ['Added', ['Zekrom']],
    ['Removed', ['Mew']],
  ]);
});

test('each shift shows its sprite, its old and new tier and which way it moved', async () => {
  const view = await tierShiftsPage();

  const gengar = row(view, 'Gengar');
  assert.match(gengar.className, /\btier-entry\b/);
  assert.match(gengar.className, /\btier--S\b/);
  assert.match(gengar.className, /\bshift-row--up\b/);
  assert.ok(gengar.querySelector('img'));
  assert.deepEqual(tiers(gengar), [['tier-badge tier-badge--A', 'A'], ['tier-badge tier-badge--S', 'S']]);
  assert.equal(gengar.querySelector('.shift-arrow').textContent, UP_ARROW);
  const snorlax = row(view, 'Snorlax');
  assert.match(snorlax.className, /\btier--B\b/);
  assert.match(snorlax.className, /\bshift-row--down\b/);
  assert.equal(snorlax.querySelector('.shift-arrow').textContent, DOWN_ARROW);
});

test('a mon that entered or left the pool shows only the tier it had, with no arrow', async () => {
  const view = await tierShiftsPage();

  const zekrom = row(view, 'Zekrom');
  assert.match(zekrom.className, /\btier--A\b/);
  assert.deepEqual(tiers(zekrom), [['tier-badge tier-badge--A', 'A']]);
  assert.equal(zekrom.querySelector('.shift-arrow'), null);
  const mew = row(view, 'Mew');
  assert.match(mew.className, /\btier--S\b/);
  assert.deepEqual(tiers(mew), [['tier-badge tier-badge--S', 'S']]);
  assert.equal(mew.querySelector('.shift-arrow'), null);
});

test('choosing a past season in the header shows its shifts against the season before it', async () => {
  const view = await tierShiftsPage();

  await choose(view, SEASON_FILTER, String(PAST_LEAGUE));

  assert.deepEqual(shiftFetches(view), ['/api/tier-shifts', `/api/tier-shifts?season=${PAST_LEAGUE}`]);
  assert.deepEqual(groups(view), [['Rises', ['Eevee']]]);
});

test('the tab opens on the season the header already holds', async () => {
  const view = await seasonPage();
  await choose(view, SEASON_FILTER, String(PAST_LEAGUE));

  view.page.evaluate("showView('tiershifts')");
  await settled();

  assert.deepEqual(shiftFetches(view), [`/api/tier-shifts?season=${PAST_LEAGUE}`]);
  assert.deepEqual(groups(view), [['Rises', ['Eevee']]]);
});

test('a header season change while another tab is open does not fetch the shifts', async () => {
  const view = await seasonPage();
  view.page.evaluate("showView('tierlist')");
  await settled();

  await choose(view, SEASON_FILTER, String(PAST_LEAGUE));

  assert.deepEqual(shiftFetches(view), []);
});

test('the earliest season has nothing to compare against and says so', async () => {
  const view = await tierShiftsPage();

  await choose(view, SEASON_FILTER, String(FIRST_LEAGUE));

  assert.deepEqual(groups(view), []);
  assert.equal(view.$(BODY).textContent, 'No earlier season.');
});

test('a season whose tiers did not change says so', async () => {
  const view = await tierShiftsPage({ '': { ...CURRENT_SHIFTS, shifts: [] } });

  assert.deepEqual(groups(view), []);
  assert.equal(view.$(BODY).textContent, 'No tier changes.');
});

test('the current season is fetched again each time, so a tier edit shows', async () => {
  const view = await tierShiftsPage();

  view.page.evaluate("showView('tierlist')");
  view.page.evaluate("showView('tiershifts')");
  await settled();

  assert.deepEqual(shiftFetches(view), ['/api/tier-shifts', '/api/tier-shifts']);
});

test('a failed fetch says so', async () => {
  const view = await tierShiftsPage();
  view.page.evaluate('Auth').authFetch = async () => ({ ok: false, status: 500, json: async () => null });

  await choose(view, SEASON_FILTER, String(PAST_LEAGUE));

  assert.equal(view.$(BODY).textContent, "Couldn't load the tier shifts, Failed (500)");
});

test('a slow reply for an earlier choice does not replace the later one', async () => {
  const view = await tierShiftsPage();
  view.hold(`/api/tier-shifts?season=${PAST_LEAGUE}`);
  await choose(view, SEASON_FILTER, String(PAST_LEAGUE));

  await choose(view, SEASON_FILTER, 'current');
  await view.release(`/api/tier-shifts?season=${PAST_LEAGUE}`);

  assert.equal(view.$(SEASON_FILTER).value, 'current');
  assert.deepEqual(groups(view).map(([title]) => title), ['Rises', 'Drops', 'Added', 'Removed']);
});

test('the header season leaves the Tier list on its own season', async () => {
  const view = await tierShiftsPage();

  await choose(view, SEASON_FILTER, String(PAST_LEAGUE));

  assert.equal(view.$(TIER_LIST_FILTER).value, 'current');
  assert.equal(view.page.evaluate('tierListSeason'), 'current');
});

test('signing out puts Tier Shifts back on the current season', async () => {
  const view = await tierShiftsPage();
  await choose(view, SEASON_FILTER, String(PAST_LEAGUE));

  view.page.evaluate('signedOut()');
  await view.page.evaluate('ensureTierShifts()');
  await settled();

  assert.equal(view.$(SEASON_FILTER).value, 'current');
  assert.equal(shiftFetches(view).at(-1), '/api/tier-shifts');
});
