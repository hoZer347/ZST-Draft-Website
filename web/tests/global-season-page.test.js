'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const LIVE_DRAFT = 1;
const PAST_DRAFT = 2;
const SEASON = 'season-select';
const ME = 'me';
const OTHER = 'other';

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];
const DRAFTS = [
  { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'Running' },
  { id: PAST_DRAFT, leagueId: PAST_LEAGUE, league: 'ZST 4', state: 'Complete' },
];

const schedule = (league) => ({
  myTeamId: 1, weeks: 1, teams: [{ id: 1, coachId: ME, name: 'me' }, { id: 2, coachId: OTHER, name: `rival ${league}` }],
  matches: [{ id: league, week: 1, homeTeamId: 1, awayTeamId: 2, homeName: 'me', awayName: `rival ${league}`, mine: true, played: false }],
});

function answer(pathname, search) {
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, teams: [], picks: [], order: [] };
  if (pathname === `/api/drafts/${PAST_DRAFT}`) return { id: PAST_DRAFT, leagueId: PAST_LEAGUE, teams: [], picks: [], order: [] };
  if (pathname === '/api/teams')
    return search ? [{ discordId: OTHER, username: 'past coach' }] : [{ discordId: ME, username: 'me' }];
  const sched = /^\/api\/leagues\/(\d+)\/schedule$/.exec(pathname);
  if (sched) return schedule(Number(sched[1]));
  if (/\/team$/.test(pathname)) return { mons: [] };
  if (/\/playoffs$/.test(pathname)) return { rounds: [] };
  if (/\/reroll$/.test(pathname)) return { state: 'NotStarted', entries: [], myTeamId: 1, isAdmin: false, draftComplete: false, results: [] };
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function seasonPage() {
  const page = loadPage();
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  const fetched = [];
  const auth = page.evaluate('Auth');
  auth.user = () => ({ discordId: ME, username: 'me' });
  auth.authFetch = async (path) => {
    const url = new URL(path, 'http://localhost');
    fetched.push(`${url.pathname}${url.search}`);
    return { ok: true, status: 200, json: async () => answer(url.pathname, url.search) };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  return { page, fetched, $: (id) => page.document.getElementById(id) };
}

async function chooseSeason({ page, $ }, value) {
  const select = $(SEASON);
  select.value = value;
  page.fire(select, 'change');
  await settled();
}

async function openView(view, name) {
  view.fetched.length = 0;
  view.page.evaluate(`showView('${name}')`);
  await settled();
  return view.fetched;
}

test('the season sits in the header, left of the title', () => {
  const page = loadPage();
  const header = page.document.querySelector('header');
  const left = header.querySelector('.header-left');

  assert.ok(left.querySelector(`#${SEASON}`));
  assert.ok(left.querySelector('#ready'));
  assert.equal(page.document.getElementById('draft-filter-season'), null);
});

test('a divider splits the seasonal tabs and the Teambuilder from the informational ones', () => {
  const page = loadPage();
  const items = page.document.getElementById('tabs').children
    .map((c) => (c.classList.contains('tab-divider') ? '|' : c.dataset.view ?? c.id));

  assert.deepEqual(items.slice(0, items.indexOf('|') + 1),
    ['scoreboard', 'draft', 'teams', 'schedule', 'playoffs', 'reroll', 'teambuilder', '|']);
  for (const view of ['power', 'stats', 'draftstats', 'tierlist', 'tiershifts'])
    assert.ok(items.indexOf(view) > items.indexOf('|'), view);
});

test('the season defaults to the current one', async () => {
  const view = await seasonPage();

  assert.equal(view.$(SEASON).value, 'current');
  assert.deepEqual(view.$(SEASON).querySelectorAll('option').map((o) => o.value), ['current', String(PAST_LEAGUE)]);
});

for (const [name, endpoint] of [['scoreboard', 'scoreboard'], ['schedule', 'schedule'], ['playoffs', 'playoffs'], ['reroll', 'reroll']]) {
  test(`the ${name} tab reads the chosen season`, async () => {
    const view = await seasonPage();
    assert.ok((await openView(view, name)).includes(`/api/leagues/${CURRENT_LEAGUE}/${endpoint}`));

    view.fetched.length = 0;
    await chooseSeason(view, String(PAST_LEAGUE));

    assert.ok(view.fetched.includes(`/api/leagues/${PAST_LEAGUE}/${endpoint}`), view.fetched.join(', '));
    assert.ok(!view.fetched.includes(`/api/leagues/${CURRENT_LEAGUE}/${endpoint}`));
  });
}

test('the Teams tab lists and opens the chosen season\'s rosters', async () => {
  const view = await seasonPage();
  await chooseSeason(view, String(PAST_LEAGUE));
  view.fetched.length = 0;

  await view.page.evaluate('openTeamsTab()');
  await settled();

  assert.ok(view.fetched.includes(`/api/teams?season=${PAST_LEAGUE}`));
  assert.ok(view.fetched.includes(`/api/players/${OTHER}/team?season=${PAST_LEAGUE}`), view.fetched.join(', '));
  assert.deepEqual(view.$('team-tabs').children.map((b) => b.textContent), ['past coach']);
});

test('the current season\'s Teams tab opens your own roster', async () => {
  const view = await seasonPage();
  view.fetched.length = 0;

  await view.page.evaluate('openTeamsTab()');
  await settled();

  assert.ok(view.fetched.includes('/api/teams'));
  assert.ok(view.fetched.includes(`/api/players/${ME}/team`));
});

test('the teambuilder keeps the current season\'s matchups while a past one is viewed', async () => {
  const view = await seasonPage();
  await chooseSeason(view, String(PAST_LEAGUE));
  await openView(view, 'schedule');

  const matchups = await view.page.evaluate('warmMatchups()');

  assert.deepEqual(JSON.parse(JSON.stringify(matchups)), [{ w: 1, o: `rival ${CURRENT_LEAGUE}` }]);
});
