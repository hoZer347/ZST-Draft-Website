'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const ORIGIN = 'http://localhost';
const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const PAST = String(PAST_LEAGUE);
const CURRENT = 'current';
const ME = 'me-id';
const ALICE = 'alice-id';
const BOB = 'bob-id';
const SERIES = '1:0';

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];
const DRAFTS = [
  { id: 1, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'Running' },
  { id: 2, leagueId: PAST_LEAGUE, league: 'ZST 4', state: 'Complete' },
];

function draftState(id, leagueId) {
  return {
    id, leagueId, state: 'Complete', current: leagueId === CURRENT_LEAGUE, pickNumber: 1, totalPicks: 0,
    onClockTeamId: null, myTeamId: null, picksUntilMyTurn: null, isAdmin: false, ready: [], myReady: false,
    canReady: false, weeks: 1, scheduledWeeks: 1, pickTimerSeconds: 60, secondsRemaining: null, tierRules: [],
    order: [], offered: [], skips: [], onClock: [], teams: [], picks: [],
  };
}

const side = (seed, teamId, name, coachId) => ({ seed, teamId, name, coachId, avatar: null });
const PLAYOFFS = {
  myTeamId: null,
  rounds: [{
    round: 1, name: 'Final', slots: [{
      index: 0, bye: false, winnerTeamId: null,
      home: side(1, 1, 'alice', ALICE), away: side(2, 2, 'bob', BOB),
      games: [{ game: 1, matchId: 7, result: 'Pending' }],
    }],
  }],
};

const SCHEDULE = {
  myTeamId: null, weeks: 1,
  teams: [{ id: 1, coachId: ALICE, name: 'alice' }, { id: 2, coachId: BOB, name: 'bob' }],
  matches: [{
    id: 7, week: 1, homeTeamId: 1, awayTeamId: 2, homeName: 'alice', awayName: 'bob',
    homeCoachId: ALICE, awayCoachId: BOB, mine: false, played: false,
  }],
};

function answer(pathname) {
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === '/api/drafts/1') return draftState(1, CURRENT_LEAGUE);
  if (pathname === '/api/drafts/2') return draftState(2, PAST_LEAGUE);
  if (pathname === '/api/teams') return [{ discordId: ALICE, username: 'alice' }, { discordId: BOB, username: 'bob' }];
  if (/\/team$/.test(pathname)) return { mons: [] };
  if (/\/playoffs$/.test(pathname)) return PLAYOFFS;
  if (/\/schedule$/.test(pathname)) return SCHEDULE;
  return [];
}

const settled = async () => {
  for (let i = 0; i < 4; i++) await new Promise((resolve) => setImmediate(resolve));
};

async function signedInAt(search = '', hash = '') {
  const page = loadPage({ url: `${ORIGIN}/${search}${hash}` });
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  const auth = page.evaluate('Auth');
  auth.user = () => ({ discordId: ME, username: 'me' });
  auth.authFetch = async (path) => {
    const url = new URL(path, ORIGIN);
    return { ok: true, status: 200, json: async () => answer(url.pathname) };
  };
  await page.evaluate('signedIn()');
  await settled();
  const $ = (id) => page.document.getElementById(id);
  const tab = (view) => page.document.querySelector(`.tab[data-view="${view}"]`);
  return {
    page,
    $,
    history: page.history,
    search: () => page.evaluate('location.search'),
    hash: () => page.evaluate('location.hash'),
    shown: () => JSON.parse(page.evaluate('JSON.stringify(currentNav())')),
    entry: () => JSON.parse(JSON.stringify(page.history.state.nav)),
    async click(node) {
      page.fire(node, 'click');
      await settled();
    },
    clickTab(view) {
      return this.click(tab(view));
    },
    async back() {
      page.history.back();
      await settled();
    },
    async forward() {
      page.history.forward();
      await settled();
    },
  };
}

const nav = (view, fields = {}) => ({ view, season: CURRENT, team: null, series: null, ...fields });

// ── tab clicks ──────────────────────────────────────────────────────────────

test('landing writes the shown tab into the one entry it has, adding none', async () => {
  const app = await signedInAt();

  assert.equal(app.history.length, 1);
  assert.equal(app.search(), '?tab=draft');
  assert.deepEqual(app.entry(), nav('draft'));
});

test('each tab click adds one entry, and Back and Forward step through them', async () => {
  const app = await signedInAt();
  await app.clickTab('stats');
  await app.clickTab('schedule');

  assert.equal(app.history.length, 3);
  await app.back();
  assert.deepEqual(app.shown(), nav('stats'));
  assert.ok(!app.$('view-stats').hidden);
  assert.ok(app.$('view-schedule').hidden);
  await app.back();
  assert.deepEqual(app.shown(), nav('draft'));
  await app.forward();
  await app.forward();
  assert.deepEqual(app.shown(), nav('schedule'));
  assert.equal(app.search(), '?tab=schedule');
});

test('Back and Forward add no entries of their own', async () => {
  const app = await signedInAt();
  await app.clickTab('stats');
  await app.back();
  await app.forward();

  assert.equal(app.history.length, 2);
  assert.equal(app.history.index, 1);
});

test('clicking the tab already shown adds no entry', async () => {
  const app = await signedInAt();
  await app.clickTab('stats');
  await app.clickTab('stats');

  assert.equal(app.history.length, 2);
});

test('the Teambuilder tab opens elsewhere and adds no entry', async () => {
  const app = await signedInAt();
  app.page.evaluate('window.open = () => null');
  await app.clickTab('teambuilder');

  assert.equal(app.history.length, 1);
});

// ── teams ───────────────────────────────────────────────────────────────────

test('the Teams tab is one entry naming the team it opened, and Back closes it', async () => {
  const app = await signedInAt();
  await app.clickTab('scoreboard');
  await app.clickTab('teams');

  assert.equal(app.history.length, 3);
  assert.deepEqual(app.shown(), nav('teams', { team: ALICE }));
  await app.back();
  assert.ok(app.$('team-page').hidden);
  assert.deepEqual(app.shown(), nav('scoreboard'));
});

test('flipping between rosters adds an entry per team', async () => {
  const app = await signedInAt();
  await app.clickTab('teams');
  const bob = app.$('team-player-list').querySelectorAll('.player').find((row) => row.dataset.coachId === BOB);
  await app.click(bob);

  assert.deepEqual(app.shown(), nav('teams', { team: BOB }));
  await app.back();
  assert.deepEqual(app.shown(), nav('teams', { team: ALICE }));
  await app.forward();
  assert.deepEqual(app.shown(), nav('teams', { team: BOB }));
});

test('Escape closing the team page is an entry, so Back reopens the team', async () => {
  const app = await signedInAt();
  await app.clickTab('teams');
  app.page.dispatch('keydown', { key: 'Escape' });
  await settled();

  assert.deepEqual(app.shown(), nav('draft'));
  await app.back();
  assert.deepEqual(app.shown(), nav('teams', { team: ALICE }));
  assert.ok(!app.$('team-page').hidden);
});

test('a coach link into another season is one entry, and Back restores the tab and season', async () => {
  const app = await signedInAt();
  await app.clickTab('schedule');
  app.page.evaluate(`openCoachTeam('${BOB}', '${PAST}'); recordNav();`);
  await settled();

  assert.equal(app.history.length, 3);
  assert.deepEqual(app.shown(), nav('teams', { season: PAST, team: BOB }));
  await app.back();
  assert.deepEqual(app.shown(), nav('schedule'));
  assert.equal(app.page.evaluate('viewSeason'), CURRENT);
  await app.forward();
  assert.deepEqual(app.shown(), nav('teams', { season: PAST, team: BOB }));
});

test('a rendered coach link records the team it opens', async () => {
  const app = await signedInAt();
  const link = app.page.evaluate("linkCoach(document.createElement('span'), 'bob-id', 'current')");
  await app.click(link);

  assert.equal(app.history.length, 2);
  assert.deepEqual(app.entry(), nav('teams', { team: BOB }));
});

// ── season ──────────────────────────────────────────────────────────────────

test('a header season pick rewrites the current entry instead of adding one', async () => {
  const app = await signedInAt();
  await app.clickTab('schedule');
  const select = app.$('season-select');
  select.value = PAST;
  app.page.fire(select, 'change');
  await settled();

  assert.equal(app.history.length, 2);
  assert.equal(app.search(), `?tab=schedule&season=${PAST}`);
  await app.clickTab('stats');
  await app.back();
  assert.deepEqual(app.shown(), nav('schedule', { season: PAST }));
});

// ── playoff series ──────────────────────────────────────────────────────────

const seriesNode = (app) => app.$('po-bracket').querySelector('[role="button"]');

test('opening and closing a series are entries, so Back reopens it', async () => {
  const app = await signedInAt();
  await app.clickTab('playoffs');
  await app.click(seriesNode(app));

  assert.deepEqual(app.shown(), nav('playoffs', { series: SERIES }));
  assert.equal(app.history.length, 3);
  app.$('po-series').close();
  await settled();
  assert.equal(app.history.length, 4);
  assert.deepEqual(app.entry(), nav('playoffs'));
  await app.back();
  assert.ok(app.$('po-series').open);
  await app.back();
  assert.ok(!app.$('po-series').open);
  assert.deepEqual(app.entry(), nav('playoffs'));
  assert.equal(app.history.length, 4);
});

// ── links and reloads ───────────────────────────────────────────────────────

test('a link naming a tab and season opens it without adding an entry', async () => {
  const app = await signedInAt(`?tab=schedule&season=${PAST}`);

  assert.equal(app.history.length, 1);
  assert.deepEqual(app.shown(), nav('schedule', { season: PAST }));
  assert.ok(!app.$('view-schedule').hidden);
});

test('a link naming a team opens it over the remembered tab', async () => {
  const app = await signedInAt(`?tab=teams&team=${BOB}`);

  assert.deepEqual(app.shown(), nav('teams', { team: BOB }));
  assert.equal(app.history.length, 1);
  await app.clickTab('stats');
  await app.back();
  assert.deepEqual(app.shown(), nav('teams', { team: BOB }));
});

test('a link naming a series opens it once the bracket loads', async () => {
  const app = await signedInAt(`?tab=playoffs&series=${SERIES}`);

  assert.ok(app.$('po-series').open);
  assert.equal(app.search(), `?tab=playoffs&series=${encodeURIComponent(SERIES)}`);
  assert.equal(app.history.length, 1);
});

test('a link naming an unknown or admin-only tab lands on the draft and says so', async () => {
  for (const tab of ['nothing', 'tiers']) {
    const app = await signedInAt(`?tab=${tab}`);

    assert.deepEqual(app.shown(), nav('draft'));
    assert.equal(app.search(), '?tab=draft');
  }
});

test('the fragment rides along through every entry', async () => {
  const app = await signedInAt('', '#top');
  await app.clickTab('stats');

  assert.equal(app.hash(), '#top');
  assert.equal(app.search(), '?tab=stats');
});

test('an entry the app never wrote is read from its address', async () => {
  const app = await signedInAt();
  app.history.pushState(null, '', '/?tab=stats');
  app.history.pushState(null, '', '/?tab=schedule');
  await app.back();

  assert.deepEqual(app.shown(), nav('stats'));
});
