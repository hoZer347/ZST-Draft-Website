'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const ORIGIN = 'http://localhost';
const LEAGUE = 10;
const ME = 'me-id';
const ALICE = 'alice-id';
const BOB = 'bob-id';
const SERIES = '1:0';

const DRAFT = {
  id: 1, leagueId: LEAGUE, state: 'Complete', pickNumber: 1, totalPicks: 0, onClockTeamId: null, myTeamId: null,
  picksUntilMyTurn: null, isAdmin: false, ready: [], myReady: false, canReady: false, weeks: 1, scheduledWeeks: 1,
  pickTimerSeconds: 60, secondsRemaining: null, tierRules: [], order: [], offered: [], skips: [], teams: [], picks: [],
};

const PLAYERS = [
  { discordId: ME, username: 'me', hasTeam: true },
  { discordId: ALICE, username: 'alice', hasTeam: true },
  { discordId: BOB, username: 'bob', hasTeam: true },
];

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

function answer(pathname) {
  if (pathname === '/api/drafts') return [{ id: 1, leagueId: LEAGUE }];
  if (pathname === '/api/drafts/1') return DRAFT;
  if (pathname === '/api/players') return PLAYERS;
  if (/\/team$/.test(pathname)) return { mons: [] };
  if (/\/playoffs$/.test(pathname)) return PLAYOFFS;
  return [];
}

const settled = async () => {
  for (let i = 0; i < 4; i++) await new Promise((resolve) => setImmediate(resolve));
};

async function signedInAt(search = '') {
  const page = loadPage({ url: `${ORIGIN}/${search}` });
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
  return {
    page,
    $,
    history: page.history,
    search: () => page.evaluate('location.search'),
    shown: () => JSON.parse(page.evaluate('JSON.stringify(currentNav())')),
    entry: () => JSON.parse(JSON.stringify(page.history.state.nav)),
    async click(node) {
      page.fire(node, 'click');
      await settled();
    },
    clickTab(view) {
      return this.click(page.document.querySelector(`.tab[data-view="${view}"]`));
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

const nav = (view, fields = {}) => ({ view, season: 'current', team: null, series: null, ...fields });

test('landing writes the shown tab into the one entry it has, adding none', async () => {
  const app = await signedInAt();

  assert.equal(app.history.length, 1);
  assert.equal(app.search(), '?tab=draft');
});

test('each tab click adds one entry, and Back and Forward step through them', async () => {
  const app = await signedInAt();
  await app.clickTab('stats');
  await app.clickTab('schedule');
  await app.clickTab('schedule');

  assert.equal(app.history.length, 3);
  await app.back();
  assert.deepEqual(app.shown(), nav('stats'));
  assert.ok(!app.$('view-stats').hidden);
  await app.back();
  assert.deepEqual(app.shown(), nav('draft'));
  await app.forward();
  await app.forward();
  assert.deepEqual(app.shown(), nav('schedule'));
  assert.equal(app.history.length, 3);
});

test('teams are entries, and Escape closing one is too', async () => {
  const app = await signedInAt();
  await app.clickTab('teams');
  const bob = app.$('team-player-list').children.find((li) => li.dataset.coachId === BOB);
  await app.click(bob);
  app.page.dispatch('keydown', { key: 'Escape' });
  await settled();

  assert.deepEqual(app.shown(), nav('draft'));
  await app.back();
  assert.deepEqual(app.shown(), nav('teams', { team: BOB }));
  await app.back();
  assert.deepEqual(app.shown(), nav('teams', { team: ME }));
  await app.back();
  assert.ok(app.$('team-page').hidden);
});

test('opening and closing a series are entries, so Back reopens it', async () => {
  const app = await signedInAt();
  await app.clickTab('playoffs');
  await app.click(app.$('po-bracket').querySelector('.po-sides'));

  assert.deepEqual(app.shown(), nav('playoffs', { series: SERIES }));
  app.$('po-series').close();
  await settled();
  assert.deepEqual(app.entry(), nav('playoffs'));
  await app.back();
  assert.ok(app.$('po-series').open);
});

test('a link naming a team or series opens it without adding an entry', async () => {
  const team = await signedInAt(`?tab=teams&team=${BOB}`);
  assert.deepEqual(team.shown(), nav('teams', { team: BOB }));
  assert.equal(team.history.length, 1);

  const series = await signedInAt(`?tab=playoffs&series=${SERIES}`);
  assert.ok(series.$('po-series').open);
  assert.equal(series.history.length, 1);
});

test('a link naming an unknown tab lands on the draft and says so', async () => {
  const app = await signedInAt('?tab=nothing');

  assert.deepEqual(app.shown(), nav('draft'));
  assert.equal(app.search(), '?tab=draft');
});
