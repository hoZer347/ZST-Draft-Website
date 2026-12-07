'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const LEAGUE = 10;
const DRAFT = 1;
const ME = 2;
const OTHER = 1;
const THIRD = 3;
const TIME = 600;

const settled = () => new Promise((resolve) => setImmediate(resolve));

function team(id, coachName) {
  return { id, name: coachName, coachName, coachId: `c${id}`, skipsRemaining: 2, avatarUrl: null };
}

function pick(pickNumber, teamId, name, tier) {
  return {
    id: pickNumber, pickNumber, teamId, name, tier, slot: tier, dexNumber: pickNumber,
    sprite: name.toLowerCase(), teraType: null, otherOptions: [],
  };
}

function slot(teamId, position) {
  return { teamId, position, secondsRemaining: TIME, offered: [] };
}

function draftState(
  picks,
  { state = 'Running', current = true, myTeamId = ME, onClock = [slot(OTHER, 0), slot(ME, 1)] } = {}) {
  return {
    id: DRAFT, leagueId: LEAGUE, league: 'ZST 5', state, current,
    pickNumber: picks.length + 1, totalPicks: 12, onClockTeamId: onClock[0]?.teamId ?? null, myTeamId,
    picksUntilMyTurn: 0, isAdmin: false, ready: [], myReady: false, canReady: false,
    weeks: 8, scheduledWeeks: 8, pickTimerSeconds: 3600, secondsRemaining: null,
    offered: [], skips: [], picks,
    tierRules: ['S', 'A', 'B', 'C'].map((tier) => ({ tier, slotsPerTeam: 3, optionsOffered: 3 })),
    teams: [team(OTHER, 'alice'), team(ME, 'bob'), team(THIRD, 'carol')],
    order: [OTHER, ME, THIRD],
    onClock,
  };
}

async function draftPage(initial) {
  const page = loadPage();
  const current = { state: initial };
  const auth = page.evaluate('Auth');
  auth.user = () => null;
  auth.authFetch = async (path) => {
    const { pathname } = new URL(path, 'http://localhost');
    const body = pathname === '/api/seasons' ? [{ id: LEAGUE, name: 'ZST 5', current: true }]
      : pathname === '/api/drafts' ? [{ id: DRAFT, leagueId: LEAGUE, league: 'ZST 5', state: 'Running' }]
        : pathname === `/api/drafts/${DRAFT}` ? current.state
          : [];
    return { ok: true, status: 200, json: async () => body };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  const rows = () => page.document.querySelectorAll('.team-row');
  const cards = () => page.document.getElementById('turn-cards').children;
  const rowOf = (card) => card.querySelectorAll('.team-row')[0];
  const refresh = async (state) => {
    current.state = state;
    await page.evaluate('hydrateDraft()');
    await settled();
  };
  return { rows, cards, rowOf, refresh };
}

const tiles = (row) => row.children;
const titles = (row) => tiles(row).map((tile) => tile.title);

const MIXED = [
  pick(1, OTHER, 'Garchomp', 'S'),
  pick(2, ME, 'Dragonite', 'S'),
  pick(3, ME, 'Keldeo', 'A'),
  pick(4, OTHER, 'Eevee', 'C'),
  pick(5, ME, 'Pikachu', 'C'),
];

test('each turn card shows its own team in pick order, each sprite on its tier colour', async () => {
  const { cards, rowOf } = await draftPage(draftState(MIXED));
  const [mine, theirs] = cards();

  assert.deepEqual(tiles(rowOf(mine)).map((tile) => tile.className), [
    'team-mon tier--S',
    'team-mon tier--A',
    'team-mon tier--C',
  ]);
  assert.deepEqual(titles(rowOf(mine)), ['Dragonite', 'Keldeo', 'Pikachu']);
  assert.deepEqual(titles(rowOf(theirs)), ['Garchomp', 'Eevee']);
  assert.ok(tiles(rowOf(mine)).every((tile) => tile.querySelector('img').src.endsWith(`/sprites/pokemon/${tile.title.toLowerCase()}`)));
  assert.ok(tiles(rowOf(mine)).every((tile) => tile.textContent === ''));
});

test('the row closes the turn card, under its tier selector', async () => {
  const { cards, rowOf } = await draftPage(draftState(MIXED));

  for (const card of cards()) {
    assert.ok(card.children.indexOf(rowOf(card)) > card.children.indexOf(card.querySelector('.tiers')));
    assert.equal(card.children.at(-1), rowOf(card));
  }
});

test('a coach off the clock sees only the drafting team, not their own', async () => {
  const { rows } = await draftPage(draftState(MIXED, { onClock: [slot(OTHER, 0)] }));

  assert.equal(rows().length, 1);
  assert.deepEqual(titles(rows()[0]), ['Garchomp', 'Eevee']);
});

test('a viewer with no team still sees the drafting teams', async () => {
  const { rows } = await draftPage(draftState(MIXED, { myTeamId: null }));

  assert.deepEqual(rows().map(titles), [['Garchomp', 'Eevee'], ['Dragonite', 'Keldeo', 'Pikachu']]);
});

test('a team holding both parallel turns shows once, on its first card', async () => {
  const { rows, cards, rowOf } = await draftPage(draftState(MIXED, { onClock: [slot(ME, 0), slot(ME, 1)] }));

  assert.equal(rows().length, 1);
  assert.equal(rowOf(cards()[0]), rows()[0]);
});

test('a drafting team with no picks yet has no row', async () => {
  const { rows } = await draftPage(draftState(MIXED, { onClock: [slot(OTHER, 0), slot(THIRD, 1)] }));

  assert.deepEqual(rows().map(titles), [['Garchomp', 'Eevee']]);
});

test('a new pick joins the row and the loaded sprites stay', async () => {
  const { cards, rowOf, refresh } = await draftPage(draftState(MIXED));
  const first = tiles(rowOf(cards()[0]))[0];

  await refresh(draftState(MIXED));
  assert.equal(tiles(rowOf(cards()[0]))[0], first);

  await refresh(draftState([...MIXED, pick(6, ME, 'Snorlax', 'B')]));
  assert.deepEqual(titles(rowOf(cards()[0])), ['Dragonite', 'Keldeo', 'Pikachu', 'Snorlax']);
  assert.equal(tiles(rowOf(cards()[0]))[3].className, 'team-mon tier--B');
});

test('an undone pick leaves the row', async () => {
  const { cards, rowOf, refresh } = await draftPage(draftState(MIXED));

  await refresh(draftState(MIXED.slice(0, 3)));
  assert.deepEqual(titles(rowOf(cards()[0])), ['Dragonite', 'Keldeo']);
});

test('when the turn passes, the row follows the team now drafting', async () => {
  const { rows, refresh } = await draftPage(draftState(MIXED, { onClock: [slot(ME, 0)] }));

  await refresh(draftState(MIXED, { onClock: [slot(OTHER, 0)] }));
  assert.deepEqual(rows().map(titles), [['Garchomp', 'Eevee']]);
});

for (const [name, options] of [
  ['a finished draft', { state: 'Complete', onClock: [] }],
  ['a paused draft', { state: 'Paused' }],
  ['a past season', { current: false }],
]) {
  test(`no rows show for ${name}`, async () => {
    const { rows } = await draftPage(draftState(MIXED, options));

    assert.equal(rows().length, 0);
  });
}

test('the rows go once the draft completes', async () => {
  const { rows, refresh } = await draftPage(draftState(MIXED));

  await refresh(draftState(MIXED, { state: 'Complete', onClock: [] }));
  assert.equal(rows().length, 0);
});
