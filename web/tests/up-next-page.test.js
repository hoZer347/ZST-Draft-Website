'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const LEAGUE = 10;
const DRAFT = 1;
const ALICE = 1;
const ME = 2;
const CAROL = 3;
const DAN = 4;
const AVATAR = 'https://cdn.example/alice.png';
const TIMER_SECONDS = 600;

const settled = () => new Promise((resolve) => setImmediate(resolve));

function team(id, coachName, avatarUrl = null) {
  return { id, name: coachName, coachName, coachId: `c${id}`, skipsRemaining: 2, avatarUrl };
}

function draftState(onClockTeams, upNext, overrides = {}) {
  return {
    id: DRAFT, leagueId: LEAGUE, league: 'ZST 5', state: 'Running', current: true,
    pickNumber: 1, totalPicks: 12, onClockTeamId: onClockTeams[0] ?? null, myTeamId: ME,
    picksUntilMyTurn: null, isAdmin: false, ready: [], myReady: false, canReady: false,
    weeks: 8, scheduledWeeks: 8, pickTimerSeconds: 3600, secondsRemaining: null,
    offered: [], skips: [], picks: [],
    tierRules: ['S', 'A', 'B', 'C'].map((tier) => ({ tier, slotsPerTeam: 1, optionsOffered: 3 })),
    teams: [team(ALICE, 'alice', AVATAR), team(ME, 'bob'), team(CAROL, 'carol'), team(DAN, 'dan')],
    order: [ALICE, ME, CAROL, DAN, DAN, CAROL, ME, ALICE],
    onClock: onClockTeams.map((teamId, position) => ({ teamId, position, secondsRemaining: TIMER_SECONDS, offered: [] })),
    upNext,
    ...overrides,
  };
}

async function draftPage(state) {
  const page = loadPage();
  const served = { state };
  const auth = page.evaluate('Auth');
  auth.user = () => null;
  auth.authFetch = async (path) => {
    const { pathname } = new URL(path, 'http://localhost');
    const body = pathname === '/api/seasons' ? [{ id: LEAGUE, name: 'ZST 5', current: true }]
      : pathname === '/api/drafts' ? [{ id: DRAFT, leagueId: LEAGUE, league: 'ZST 5', state: 'Running' }]
        : pathname === `/api/drafts/${DRAFT}` ? served.state
          : [];
    return { ok: true, status: 200, json: async () => body };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  const box = page.document.getElementById('up-next');
  const entries = () => box.querySelectorAll('.up-next-entry');
  const names = () => entries().map((li) => li.querySelector('.up-next-name').textContent);
  return { page, served, box, entries, names };
}

test('the coaches up next are listed in pick order after the ones on the clock', async () => {
  const view = await draftPage(draftState([ALICE, ME], [CAROL, DAN, DAN, CAROL, ME]));

  assert.equal(view.box.hidden, false);
  assert.deepEqual(view.names(), ['carol', 'dan', 'dan', 'carol', 'bob']);
});

test('my own entry is marked and every name opens that coach', async () => {
  const view = await draftPage(draftState([ALICE, CAROL], [ME, DAN]));

  assert.deepEqual(view.entries().map((li) => li.classList.contains('up-next-entry--mine')), [true, false]);
  assert.ok(view.entries().every((li) => li.querySelector('.up-next-name').classList.contains('coach-link')));
});

test('each entry shows the coach avatar, or the blank bubble without one', async () => {
  const view = await draftPage(draftState([ME, CAROL], [ALICE, DAN]));
  const [alice, dan] = view.entries().map((li) => li.querySelector('.up-next-avatar'));

  assert.equal(alice.querySelector('img').src, AVATAR);
  assert.equal(dan.querySelector('img'), null);
  assert.ok(dan.classList.contains('up-next-avatar--blank'));
});

test('fewer turns left than the list holds shows only what remains', async () => {
  const view = await draftPage(draftState([ALICE, ME], [CAROL]));

  assert.deepEqual(view.names(), ['carol']);
});

test('the list is hidden when no turn is coming', async () => {
  const cases = [
    draftState([ALICE, ME], []),
    draftState([], [CAROL], { state: 'NotStarted' }),
    draftState([], [CAROL], { state: 'Paused' }),
    draftState([], [], { state: 'Complete' }),
    draftState([ALICE, ME], [CAROL], { current: false }),
  ];
  for (const state of cases) {
    const view = await draftPage(state);
    assert.equal(view.box.hidden, true, `${state.state}, current ${state.current}`);
  }
});

test('a pick moves the list along', async () => {
  const view = await draftPage(draftState([ALICE, ME], [CAROL, DAN, DAN, CAROL, ME]));

  view.served.state = draftState([ME, CAROL], [DAN, DAN, CAROL, ME, ALICE], { pickNumber: 2 });
  await view.page.evaluate('refreshDraft()');

  assert.deepEqual(view.names(), ['dan', 'dan', 'carol', 'bob', 'alice']);
  assert.deepEqual(view.entries().map((li) => li.classList.contains('up-next-entry--mine')), [false, false, false, true, false]);
});
