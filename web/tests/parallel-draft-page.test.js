'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const LEAGUE = 10;
const DRAFT = 1;
const ME = 2;
const OTHER = 1;
const NEXT = 3;
const MY_TIME = 600;
const OTHER_TIME = 20;
const LOW_SECONDS = 30;
const C_ORDINAL = 3;

const settled = () => new Promise((resolve) => setImmediate(resolve));

function team(id, coachName) {
  return { id, name: coachName, coachName, coachId: `c${id}`, skipsRemaining: 2, avatarUrl: null };
}

function option(id, name, tier) {
  return { pokemonEntryId: id, name, dexNumber: id, sprite: name.toLowerCase(), tier, teraType: null };
}

function slot(teamId, position, secondsRemaining, offered = []) {
  return { teamId, position, secondsRemaining, offered };
}

function draftState(onClock) {
  return {
    id: DRAFT, leagueId: LEAGUE, league: 'ZST 5', state: 'Running', current: true,
    pickNumber: 1, totalPicks: 12, onClockTeamId: onClock[0].teamId, myTeamId: ME,
    picksUntilMyTurn: onClock.some((c) => c.teamId === ME) ? 0 : 1,
    isAdmin: false, ready: [], myReady: false, canReady: false, weeks: 8, scheduledWeeks: 8,
    pickTimerSeconds: 3600, secondsRemaining: null, offered: [], skips: [], picks: [],
    tierRules: ['S', 'A', 'B', 'C'].map((tier) => ({ tier, slotsPerTeam: 1, optionsOffered: 3 })),
    teams: [team(OTHER, 'alice'), team(ME, 'bob'), team(NEXT, 'carol')],
    order: [OTHER, ME, NEXT, NEXT, ME, OTHER],
    onClock,
  };
}

async function draftPage(state) {
  const page = loadPage();
  const posts = [];
  const auth = page.evaluate('Auth');
  auth.user = () => null;
  auth.authFetch = async (path, init = {}) => {
    const { pathname } = new URL(path, 'http://localhost');
    if (init.method === 'POST') posts.push({ path: pathname, body: JSON.parse(init.body ?? 'null') });
    const body = pathname === '/api/seasons' ? [{ id: LEAGUE, name: 'ZST 5', current: true }]
      : pathname === '/api/drafts' ? [{ id: DRAFT, leagueId: LEAGUE, league: 'ZST 5', state: 'Running' }]
        : pathname === `/api/drafts/${DRAFT}` ? state
          : [];
    return { ok: true, status: 200, json: async () => body };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  const $ = (id) => page.document.getElementById(id);
  return { page, posts, $, cards: () => $('turn-cards').children };
}

const label = (card) => card.querySelector('.label').textContent;
const tierButtons = (card) => card.querySelector('.tiers').children;
const monButtons = (card) => card.querySelectorAll('.mon');

test('both coaches on the clock are listed, each beside a timer of their own', async () => {
  const view = await draftPage(draftState([slot(OTHER, 0, OTHER_TIME), slot(ME, 1, MY_TIME)]));

  assert.deepEqual(view.$('on-clock').children.map((n) => n.textContent), ['alice', 'bob']);
  assert.deepEqual(view.$('on-clock').children.map((n) => n.classList.contains('mine')), [false, true]);
  assert.deepEqual(view.$('timer').children.map((n) => n.textContent), ['0:20', '10:00']);
  assert.deepEqual(view.$('timer').children.map((n) => n.classList.contains('low')), [OTHER_TIME <= LOW_SECONDS, false]);
});

test('my card comes first and is the only one I can use', async () => {
  const view = await draftPage(draftState([
    slot(OTHER, 0, OTHER_TIME, [option(7, 'Eevee', 'C')]),
    slot(ME, 1, MY_TIME),
  ]));
  const [mine, theirs] = view.cards();

  assert.equal(view.cards().length, 2);
  assert.equal(mine.classList.contains('readonly'), false);
  assert.equal(theirs.classList.contains('readonly'), true);
  assert.ok(tierButtons(mine).some((b) => !b.disabled));
  assert.ok(tierButtons(theirs).every((b) => b.disabled));
  assert.ok(monButtons(theirs).every((b) => b.disabled));
  assert.match(label(theirs), /alice/);
  assert.equal(theirs.querySelector('.skip-btn'), null);
});

test('rolling and picking on my card post for my team', async () => {
  const view = await draftPage(draftState([
    slot(OTHER, 0, OTHER_TIME),
    slot(ME, 1, MY_TIME, [option(9, 'Pichu', 'C'), option(10, 'Riolu', 'C')]),
  ]));
  const [mine] = view.cards();

  monButtons(mine)[1].onclick();
  await settled();
  const fresh = await draftPage(draftState([slot(OTHER, 0, OTHER_TIME), slot(ME, 1, MY_TIME)]));
  tierButtons(fresh.cards()[0])[C_ORDINAL].onclick();
  await settled();

  assert.deepEqual(view.posts, [{ path: `/api/drafts/${DRAFT}/pick`, body: { teamId: ME, pokemonEntryId: 10 } }]);
  assert.deepEqual(fresh.posts, [{ path: `/api/drafts/${DRAFT}/offer`, body: { teamId: ME, tier: C_ORDINAL } }]);
});

test('my second turn at the snake waits, read-only and without a clock', async () => {
  const view = await draftPage(draftState([slot(ME, 1, MY_TIME), slot(ME, 2, null)]));
  const [now, later] = view.cards();

  assert.equal(view.cards().length, 2);
  assert.equal(now.classList.contains('readonly'), false);
  assert.equal(later.classList.contains('readonly'), true);
  assert.ok(tierButtons(later).every((b) => b.disabled));
  assert.deepEqual(view.$('on-clock').children.map((n) => n.textContent), ['bob', 'bob']);
  assert.deepEqual(view.$('timer').children.map((n) => n.textContent), ['10:00', '–']);
});

test('a coach waiting for a free slot sees both cards read-only', async () => {
  const view = await draftPage(draftState([slot(OTHER, 0, OTHER_TIME), slot(NEXT, 2, MY_TIME)]));

  assert.ok(view.cards().every((card) => card.classList.contains('readonly')));
  assert.deepEqual(view.cards().map(label).map((text) => /alice|carol/.test(text)), [true, true]);
});
