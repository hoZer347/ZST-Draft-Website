'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const PAST = String(PAST_LEAGUE);
const PAST_NAME = 'ZST 4';
const LIVE_DRAFT = 1;
const PAST_DRAFT = 2;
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

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: PAST_NAME, current: false },
];
const DRAFTS = [
  { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'Running' },
  { id: PAST_DRAFT, leagueId: PAST_LEAGUE, league: PAST_NAME, state: 'Complete' },
];

const draftTeam = (id, coachName, coachId) =>
  ({ id, name: coachName, coachName, coachId, skipsRemaining: 0, avatarUrl: null });

function draftState(extra) {
  return {
    pickNumber: 1, totalPicks: 4, onClockTeamId: null, myTeamId: null, picksUntilMyTurn: null,
    isAdmin: false, ready: [], myReady: false, canReady: false, weeks: 8, scheduledWeeks: 8,
    pickTimerSeconds: 3600, secondsRemaining: null, tierRules: [], order: [], offered: [], skips: [],
    onClock: [], picks: [],
    ...extra,
  };
}

const player = (discordId, username, avatarUrl = null) =>
  ({ discordId, username, avatarUrl, isAdmin: false, source: 'discord' });
const coach = (discordId, username, avatarUrl = null) => ({ discordId, username, avatarUrl });

const match = (id, week, homeTeamId, awayTeamId, played) =>
  ({ id, week, homeTeamId, awayTeamId, played, mine: homeTeamId === MY_TEAM || awayTeamId === MY_TEAM });

// The league as the signed-in coach sees it. `mine` and `pastMine` put you on a team in
// the current and past season, `games` is your current-season schedule.
function league({ mine = true, pastMine = mine, games = [match(1, 1, MY_TEAM, 2, false)] } = {}) {
  const live = [draftTeam(1, 'alice', ALICE), draftTeam(2, 'bob', BOB)];
  const past = [draftTeam(4, 'alice', ALICE), draftTeam(5, 'bob', BOB)];
  if (mine) live.push(draftTeam(MY_TEAM, 'me', ME));
  if (pastMine) past.push(draftTeam(6, 'me', ME));
  return {
    live: draftState({
      id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, state: 'Running', current: true,
      teams: live, order: live.map((t) => t.id), myTeamId: mine ? MY_TEAM : null,
    }),
    past: draftState({
      id: PAST_DRAFT, leagueId: PAST_LEAGUE, state: 'Complete', current: false,
      teams: past, order: past.map((t) => t.id), myTeamId: pastMine ? 6 : null,
    }),
    players: [player(ALICE, 'alice'), player(BOB, 'bob', AVATAR), player(ME, 'me')],
    coaches: [coach(ALICE, 'alice'), coach(BOB, 'bob', AVATAR), ...(mine ? [coach(ME, 'me')] : [])],
    pastCoaches: [coach(ALICE, 'alice'), coach(BOB, 'bob', AVATAR), ...(pastMine ? [coach(ME, 'me')] : [])],
    schedule: {
      myTeamId: mine ? MY_TEAM : null, weeks: 1,
      teams: live.map((t) => ({ id: t.id, coachId: t.coachId, name: t.coachName })),
      matches: mine ? games : [],
    },
  };
}

function answer(data, { pathname, searchParams }) {
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return data.live;
  if (pathname === `/api/drafts/${PAST_DRAFT}`) return data.past;
  if (pathname === '/api/players') return data.players;
  if (pathname === '/api/teams') return searchParams.get('season') === PAST ? data.pastCoaches : data.coaches;
  if (/\/team$/.test(pathname)) return { mons: [] };
  if (/^\/api\/leagues\/\d+\/schedule$/.test(pathname)) return data.schedule;
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function leaguePage({ signedIn = true, ...shape } = {}) {
  const data = league(shape);
  const page = loadPage();
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  const fetched = [];
  const auth = page.evaluate('Auth');
  auth.user = () => (signedIn ? { discordId: ME, username: 'me' } : null);
  auth.authFetch = async (path) => {
    const url = new URL(path, 'http://localhost');
    fetched.push(`${url.pathname}${url.search}`);
    return { ok: true, status: 200, json: async () => answer(data, url) };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await page.evaluate('loadSeasons()');
  await page.evaluate('refreshNextMatchup()');
  await settled();
  return { page, fetched, $: (id) => page.document.getElementById(id) };
}

async function openTeams(view) {
  await view.page.evaluate('openTeamsTab()');
  await settled();
}

// The season the address names, as a visitor typing its fragment.
async function chooseSeason(view, name) {
  view.page.evaluate('el.app.hidden = false');
  view.page.history.navigate(`#${name}`);
  await settled();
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

test('the Teams tab shows the draft\'s roster rows in place of the buttons', async () => {
  const view = await leaguePage();
  await openTeams(view);

  const rows = view.$(TEAMS_LIST).querySelectorAll('.player');
  assert.deepEqual(rows.map((li) => li.querySelector('.player-name').textContent), ['alice', 'bob', 'me']);
  assert.equal(row(view, TEAMS_LIST, BOB).querySelector('.player-avatar').src, AVATAR);
  assert.ok(row(view, TEAMS_LIST, ALICE).querySelector('.player-avatar').classList.contains('player-avatar--blank'));
  assert.equal(view.$('team-roster').hidden, false);
  assert.equal(view.page.document.querySelectorAll('.team-tab').length, 0);
});

test('the open team\'s row is the selected one', async () => {
  const view = await leaguePage();
  await openTeams(view);

  const active = view.$(TEAMS_LIST).querySelectorAll('.active');
  assert.deepEqual(active.map((li) => li.dataset.coachId), [ME]);
  assert.equal(active[0].getAttribute('aria-current'), 'true');
});

test('picking a row shows that coach\'s team and moves the selection without refetching the roster', async () => {
  const view = await leaguePage();
  await openTeams(view);
  view.fetched.length = 0;

  view.page.fire(row(view, TEAMS_LIST, BOB), 'click');
  await settled();

  assert.ok(view.fetched.includes(`/api/players/${BOB}/team`), view.fetched.join(', '));
  assert.ok(!view.fetched.includes('/api/teams'), view.fetched.join(', '));
  assert.equal(view.$('team-page').hidden, false);
  assert.deepEqual(view.$(TEAMS_LIST).querySelectorAll('.active').map((li) => li.dataset.coachId), [BOB]);
});

test('Enter on a row opens that coach\'s team', async () => {
  const view = await leaguePage();
  await openTeams(view);
  view.fetched.length = 0;

  view.page.fire(row(view, TEAMS_LIST, ALICE), 'keydown', { key: 'Enter' });
  await settled();

  assert.ok(view.fetched.includes(`/api/players/${ALICE}/team`), view.fetched.join(', '));
});

test('a past season\'s Teams roster opens teams in that season', async () => {
  const view = await leaguePage();
  await chooseSeason(view, PAST_NAME);
  await openTeams(view);
  view.fetched.length = 0;

  view.page.fire(row(view, TEAMS_LIST, BOB), 'click');
  await settled();

  assert.ok(view.fetched.includes(`/api/players/${BOB}/team?season=${PAST}`), view.fetched.join(', '));
  assert.equal(decodeURIComponent(view.page.evaluate('location.hash')), `#${PAST_NAME}`);
});

test('closing the team page empties and hides its roster', async () => {
  const view = await leaguePage();
  await openTeams(view);

  view.page.evaluate('closeTeam()');

  assert.equal(view.$(TEAMS_LIST).children.length, 0);
  assert.equal(view.$('team-roster').hidden, true);
});

test('with no teams the roster is hidden', async () => {
  const view = await leaguePage({ mine: false });
  view.page.evaluate("Auth.authFetch = async () => ({ ok: true, status: 200, json: async () => [] })");
  await openTeams(view);

  assert.equal(view.$('team-roster').hidden, true);
});

test('both rosters mark you and your next opponent', async () => {
  const view = await leaguePage();
  await openTeams(view);

  const expected = { [ALICE]: null, [BOB]: 'next', [ME]: 'me' };
  assert.deepEqual(marks(view, DRAFT_LIST), expected);
  assert.deepEqual(marks(view, TEAMS_LIST), expected);
});

test('your next opponent\'s row is highlighted in both rosters', async () => {
  const view = await leaguePage();
  await openTeams(view);

  assert.deepEqual(highlighted(view, DRAFT_LIST), [BOB]);
  assert.deepEqual(highlighted(view, TEAMS_LIST), [BOB]);
});

test('your own row is highlighted in both rosters, whichever team is open', async () => {
  const view = await leaguePage();
  await openTeams(view);
  view.page.fire(row(view, TEAMS_LIST, BOB), 'click');
  await settled();

  assert.deepEqual(highlighted(view, DRAFT_LIST, 'me'), [ME]);
  assert.deepEqual(highlighted(view, TEAMS_LIST, 'me'), [ME]);
});

test('the marks are labelled symbols and leave the names alone', async () => {
  const view = await leaguePage();
  await openTeams(view);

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

test('a past season marks you but no next opponent', async () => {
  const view = await leaguePage();
  await chooseSeason(view, PAST_NAME);
  await openTeams(view);

  const expected = { [ALICE]: null, [BOB]: null, [ME]: 'me' };
  assert.deepEqual(marks(view, DRAFT_LIST), expected);
  assert.deepEqual(marks(view, TEAMS_LIST), expected);
});

test('no marks when you coach no team in the season', async () => {
  const view = await leaguePage({ mine: false });
  await openTeams(view);

  assert.deepEqual(marks(view, DRAFT_LIST), { [ALICE]: null, [BOB]: null, [ME]: null });
  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: null });
});

test('no marks when signed out', async () => {
  const view = await leaguePage({ signedIn: false, mine: false });
  await openTeams(view);

  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: null });
});

test('no next opponent once your games are played', async () => {
  const view = await leaguePage({ games: [match(1, 1, MY_TEAM, 2, true)] });
  await openTeams(view);

  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: null, [ME]: 'me' });
  assert.deepEqual(highlighted(view, TEAMS_LIST), []);
});

test('a new result moves the next opponent mark', async () => {
  const view = await leaguePage({ games: [match(1, 1, MY_TEAM, 2, false), match(2, 2, 1, MY_TEAM, false)] });
  await openTeams(view);
  assert.equal(marks(view, TEAMS_LIST)[BOB], 'next');

  view.page.evaluate(`currentSchedule = null; Auth.authFetch = async () => ({ ok: true, status: 200, json: async () => (${JSON.stringify(league({ games: [match(1, 1, MY_TEAM, 2, true), match(2, 2, 1, MY_TEAM, false)] }).schedule)}) })`);
  await view.page.evaluate('refreshNextMatchup()');

  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: 'next', [BOB]: null, [ME]: 'me' });
  assert.deepEqual(highlighted(view, TEAMS_LIST), [ALICE]);
});

test('a past season you sat out marks no one, though you coach the current one', async () => {
  const view = await leaguePage({ pastMine: false });
  await chooseSeason(view, PAST_NAME);
  await openTeams(view);

  assert.deepEqual(marks(view, DRAFT_LIST), { [ALICE]: null, [BOB]: null });
  assert.deepEqual(marks(view, TEAMS_LIST), { [ALICE]: null, [BOB]: null });
});
