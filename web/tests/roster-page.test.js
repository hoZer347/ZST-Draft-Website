'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const ORIGIN = 'http://localhost';
const LEAGUE = 10;
const ME = 'me-id';
const ALICE = 'alice-id';
const BOB = 'bob-id';
const AVATAR = 'https://cdn.example/bob.png';
const MY_TEAM = 3;
const DRAFT_LIST = 'player-list';
const TEAMS_LIST = 'team-player-list';
const MARK = '.player-mark';
const MARK_ME = 'player-mark--me';
const MARK_NEXT = 'player-mark--next';

const draftTeam = (id, coachName, coachId) => ({ id, name: coachName, coachName, coachId, skipsRemaining: 0 });
const player = (discordId, username, hasTeam, avatarUrl = null) =>
  ({ discordId, username, avatarUrl, hasTeam, isAdmin: false });
const match = (id, week, homeTeamId, awayTeamId, played) =>
  ({ id, week, homeTeamId, awayTeamId, played, mine: homeTeamId === MY_TEAM || awayTeamId === MY_TEAM });

// The league as the signed-in coach sees it. `mine` puts you on a team, `games` is
// your schedule.
function league({ mine = true, games = [match(1, 1, MY_TEAM, 2, false)] } = {}) {
  const teams = [draftTeam(1, 'alice', ALICE), draftTeam(2, 'bob', BOB)];
  if (mine) teams.push(draftTeam(MY_TEAM, 'me', ME));
  return {
    draft: {
      id: 1, leagueId: LEAGUE, state: 'Complete', pickNumber: 1, totalPicks: 0, onClockTeamId: null,
      myTeamId: mine ? MY_TEAM : null, picksUntilMyTurn: null, isAdmin: false, ready: [], myReady: false,
      canReady: false, weeks: 1, scheduledWeeks: 1, pickTimerSeconds: 60, secondsRemaining: null, tierRules: [],
      order: teams.map((t) => t.id), offered: [], skips: [], teams, picks: [],
    },
    players: [player(ALICE, 'alice', true), player(BOB, 'bob', true, AVATAR), player(ME, 'me', mine)],
    schedule: {
      myTeamId: mine ? MY_TEAM : null, weeks: 1,
      teams: teams.map((t) => ({ id: t.id, coachId: t.coachId, name: t.coachName })),
      matches: mine ? games : [],
    },
  };
}

function answer(data, pathname) {
  if (pathname === '/api/drafts') return [{ id: 1, leagueId: LEAGUE }];
  if (pathname === '/api/drafts/1') return data.draft;
  if (pathname === '/api/players') return data.players;
  if (/\/team$/.test(pathname)) return { mons: [] };
  if (pathname === `/api/leagues/${LEAGUE}/schedule`) return data.schedule;
  return [];
}

const settled = async () => {
  for (let i = 0; i < 4; i++) await new Promise((resolve) => setImmediate(resolve));
};

async function leaguePage({ signedIn = true, ...shape } = {}) {
  const data = league(shape);
  const page = loadPage({ url: `${ORIGIN}/` });
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  const fetched = [];
  const auth = page.evaluate('Auth');
  auth.user = () => (signedIn ? { discordId: ME, username: 'me' } : null);
  auth.authFetch = async (path) => {
    const url = new URL(path, ORIGIN);
    fetched.push(url.pathname);
    return { ok: true, status: 200, json: async () => answer(data, url.pathname) };
  };
  if (signedIn) await page.evaluate('signedIn()');
  else {
    await page.evaluate('hydrateDraft()');
    await page.evaluate('refreshNextMatchup()');
  }
  await settled();
  await page.evaluate('openTeamsTab()');
  await settled();
  return { page, fetched, $: (id) => page.document.getElementById(id) };
}

const row = (view, list, coachId) =>
  view.$(list).querySelectorAll('.player').find((li) => li.dataset.coachId === coachId);

// The coach ids of a list's rows highlighted as `kind`: 'me' or 'next'.
const highlighted = (view, list, kind = 'next') =>
  view.$(list).querySelectorAll('.player').filter((li) => li.classList.contains(`player--${kind}`)).map((li) => li.dataset.coachId);

// Each coach's mark in a list, by coach id: 'me', 'next' or null.
function marks(view, list) {
  return Object.fromEntries(view.$(list).querySelectorAll('.player').map((li) => {
    const mark = li.querySelector(MARK);
    const kind = mark.hidden ? null : mark.className.replace('player-mark player-mark--', '');
    return [li.dataset.coachId, kind];
  }));
}

test('the Teams tab shows roster rows for every coach with a team in place of the buttons', async () => {
  const view = await leaguePage();

  const rows = view.$(TEAMS_LIST).querySelectorAll('.player');
  assert.deepEqual(rows.map((li) => li.querySelector('.player-name').textContent), ['alice', 'bob', 'me']);
  assert.equal(row(view, TEAMS_LIST, BOB).querySelector('.player-avatar').src, AVATAR);
  assert.equal(view.$('team-roster').hidden, false);
  assert.equal(view.page.document.querySelectorAll('.team-tab').length, 0);
});

test('the open team\'s row is the selected one', async () => {
  const view = await leaguePage();

  const active = view.$(TEAMS_LIST).querySelectorAll('.active');
  assert.deepEqual(active.map((li) => li.dataset.coachId), [ME]);
  assert.equal(active[0].getAttribute('aria-current'), 'true');
});

test('picking a row shows that coach\'s team and moves the selection', async () => {
  const view = await leaguePage();
  view.fetched.length = 0;

  view.page.fire(row(view, TEAMS_LIST, BOB), 'click');
  await settled();

  assert.ok(view.fetched.includes(`/api/players/${BOB}/team`), view.fetched.join(', '));
  assert.equal(view.$('team-page').hidden, false);
  assert.deepEqual(view.$(TEAMS_LIST).querySelectorAll('.active').map((li) => li.dataset.coachId), [BOB]);
});

test('closing the team page empties and hides its roster', async () => {
  const view = await leaguePage();

  view.page.evaluate('closeTeam()');

  assert.equal(view.$(TEAMS_LIST).children.length, 0);
  assert.equal(view.$('team-roster').hidden, true);
});

test('both rosters mark you and your next opponent', async () => {
  const view = await leaguePage();

  assert.deepEqual(marks(view, DRAFT_LIST), { [ALICE]: null, [BOB]: 'next', [ME]: 'me' });
  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: 'next', [ME]: 'me' });
});

test('your next opponent\'s row is highlighted in both rosters', async () => {
  const view = await leaguePage();

  assert.deepEqual(highlighted(view, DRAFT_LIST), [BOB]);
  assert.deepEqual(highlighted(view, TEAMS_LIST), [BOB]);
});

test('your own row is highlighted in both rosters, whichever team is open', async () => {
  const view = await leaguePage();
  view.page.fire(row(view, TEAMS_LIST, BOB), 'click');
  await settled();

  assert.deepEqual(highlighted(view, DRAFT_LIST, 'me'), [ME]);
  assert.deepEqual(highlighted(view, TEAMS_LIST, 'me'), [ME]);
});

test('the marks are labelled symbols and leave the names alone', async () => {
  const view = await leaguePage();

  for (const list of [DRAFT_LIST, TEAMS_LIST]) {
    const mine = row(view, list, ME).querySelector(MARK);
    const next = row(view, list, BOB).querySelector(MARK);
    assert.ok(mine.classList.contains(MARK_ME));
    assert.ok(next.classList.contains(MARK_NEXT));
    assert.equal(mine.getAttribute('aria-label'), 'You');
    assert.equal(next.getAttribute('aria-label'), 'Next opponent');
    assert.equal(mine.getAttribute('role'), 'img');
    assert.equal(mine.textContent, '');
    assert.equal(row(view, list, ME).querySelector('.player-name').textContent, 'me');
  }
});

test('no marks when you coach no team', async () => {
  const view = await leaguePage({ mine: false });

  assert.deepEqual(marks(view, DRAFT_LIST), { [ALICE]: null, [BOB]: null, [ME]: null });
  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: null });
});

test('no marks when signed out', async () => {
  const view = await leaguePage({ signedIn: false, mine: false });

  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: null });
});

test('no next opponent once your games are played', async () => {
  const view = await leaguePage({ games: [match(1, 1, MY_TEAM, 2, true)] });

  assert.deepEqual(marks(view, DRAFT_LIST), { [ALICE]: null, [BOB]: null, [ME]: 'me' });
  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: null, [ME]: 'me' });
  assert.deepEqual(highlighted(view, TEAMS_LIST), []);
});
