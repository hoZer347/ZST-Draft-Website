'use strict';

const assert = require('node:assert/strict');
const { test } = require('node:test');

const {
  buildPoolIndex, buildState, coachMap, createDraftDriver, pickDelaySeconds, planTurns, tierOrder, turnStartMs, unplayableEntries,
} = require('../lib/draft');

const TIMER = 86400;
const NOW = 1_000_000_000;
const MIN = 60;
const MAX = 120;
const BOT_TEAM = 2;
const USER_TEAM = 1;

test('bot delays fall between the minimum and maximum', () => {
  assert.equal(pickDelaySeconds(() => 0, MIN, MAX), MIN);
  assert.equal(pickDelaySeconds(() => 0.5, MIN, MAX), 90);
  assert.ok(pickDelaySeconds(() => 0.999, MIN, MAX) < MAX);
});

test('a turn started when the clock began counting down', () => {
  assert.equal(turnStartMs({ secondsRemaining: TIMER - 30 }, TIMER, NOW), NOW - 30_000);
});

function draftWith(slots) {
  return { pickTimerSeconds: TIMER, onClock: slots };
}

test('a bot acts only once its random delay has passed since its turn began', () => {
  const delays = new Map();
  const slot = { position: 4, teamId: BOT_TEAM, secondsRemaining: TIMER - 59 };
  const early = planTurns({ draft: draftWith([slot]), botTeamIds: new Set([BOT_TEAM]), nowMs: NOW, delays, random: () => 0, minSeconds: MIN, maxSeconds: MAX });
  assert.equal(early.due.length, 0);
  assert.equal(early.waitMs, 1000);
  const late = planTurns({
    draft: draftWith([{ ...slot, secondsRemaining: TIMER - 60 }]), botTeamIds: new Set([BOT_TEAM]), nowMs: NOW, delays, random: () => 0.9, minSeconds: MIN, maxSeconds: MAX,
  });
  assert.deepEqual(late.due.map((s) => s.position), [4], 'the delay chosen first is kept across polls');
});

test('the user is never played for and paused slots are left alone', () => {
  const plan = planTurns({
    draft: draftWith([
      { position: 1, teamId: USER_TEAM, secondsRemaining: 0 },
      { position: 2, teamId: BOT_TEAM, secondsRemaining: null },
    ]),
    botTeamIds: new Set([BOT_TEAM]), nowMs: NOW, delays: new Map(), random: () => 0, minSeconds: MIN, maxSeconds: MAX,
  });
  assert.equal(plan.due.length, 0);
  assert.equal(plan.waitMs, null);
});

test('the tier the net chose is tried first, then the other legal ones', () => {
  assert.deepEqual(tierOrder(2, [true, false, true, true]), [2, 0, 3]);
});

test('DraftDecide state counts each coach roster, tiers, owners, megas and skips', () => {
  const species = [{ Id: 'a' }, { Id: 'b' }, { Id: 'c' }];
  const speciesIndex = (mon) => species.findIndex((s) => s.Id === mon.name.replace(/^m-/, ''));
  const order = [{ name: 'a' }, { name: 'b' }, { name: 'c' }];
  const index = buildPoolIndex(order, species, speciesIndex);
  const draft = {
    order: [10, 20, 20, 10],
    teams: [{ id: 10, skipsRemaining: 5 }, { id: 20, skipsRemaining: 4 }],
    picks: [
      { teamId: 10, name: 'b', tier: 'A' },
      { teamId: 20, name: 'm-c', sprite: 'c-mega', tier: 'S' },
      { teamId: 20, name: 'a', tier: 'C', wasReroll: true },
    ],
  };
  const coachOf = coachMap(draft);
  const state = buildState(draft, { position: 2, teamId: 20 }, coachOf, index);
  assert.equal(state.Coaches, 2);
  assert.equal(state.Turn, 2);
  assert.equal(state.OnClock, 1);
  assert.deepEqual(state.Order, [0, 1, 1, 0]);
  assert.deepEqual(state.Roster, [[1], [2]]);
  assert.deepEqual(state.TierFilled, [[0, 1, 0, 0], [1, 0, 0, 0]]);
  assert.deepEqual(state.Owner, [-1, 0, 1]);
  assert.deepEqual(state.HasMega, [false, true]);
  assert.deepEqual(state.SkipsLeft, [5, 4]);
});

test('the driver never acts on the user slot and plays the bot turn after its delay', async () => {
  const user = { DiscordId: '1', Name: 'Coach' };
  const manifest = { Bots: [3, 4, 5, 6, 7, 8, 9] };
  let clock = NOW;
  const posted = [];
  const pool = [{ name: 'a', tier: 'S', pokemonEntryId: 11 }, { name: 'b', tier: 'S', pokemonEntryId: 12 }];
  const pokedex = [
    { id: 11, name: 'a', tier: 'S', drafted: false },
    { id: 12, name: 'b', tier: 'S', drafted: false },
    { id: 13, name: 'ghost', tier: 'A', drafted: false },
  ];
  const teams = [{ id: USER_TEAM, coachId: '1', skipsRemaining: 5 }, { id: BOT_TEAM, coachId: 'demo-net-3', skipsRemaining: 5 }];
  const draft = () => ({
    id: 1, leagueId: 1, state: posted.some((p) => p.path.endsWith('/pick')) ? 'Complete' : 'Running', pickTimerSeconds: TIMER, order: [USER_TEAM, BOT_TEAM], teams, picks: [],
    onClock: [
      { position: 0, teamId: USER_TEAM, secondsRemaining: 0, offered: pool },
      { position: 1, teamId: BOT_TEAM, secondsRemaining: TIMER - (clock - NOW) / 1000, offered: pool },
    ],
  });
  const api = {
    mint: async () => {},
    call: async (account, method, path, body) => {
      if (method === 'GET' && path === '/api/drafts') return [{ id: 1 }];
      if (method === 'GET' && path === '/api/pool') return pool;
      if (method === 'GET' && path === '/api/admin/pokedex') return pokedex;
      if (method === 'GET') return draft();
      posted.push({ account: account.id, path, body });
      return {};
    },
  };
  const session = {
    Request: async (message) => (message.Op === 'League'
      ? { Entries: [{ Id: 'a', Tier: 0 }, { Id: 'b', Tier: 0 }] }
      : { Entry: 1 }),
  };
  const species = [{ Id: 'a' }, { Id: 'b' }];
  const universe = new Set(['a', 'b']);
  const driver = createDraftDriver({
    api,
    config: { CoachCount: 8, Weeks: 7, PickTimerSeconds: TIMER, BotDelayMinSeconds: MIN, BotDelayMaxSeconds: MAX, DraftPollSeconds: 2 },
    user,
    manifest,
    session,
    species,
    universe,
    speciesIndex: (mon) => species.findIndex((s) => s.Id === mon.name),
    sleep: async (ms) => { clock += ms; },
    random: () => 0,
    now: () => clock,
  });
  await driver.run();
  const picks = posted.filter((p) => p.path.endsWith('/pick'));
  assert.deepEqual(picks, [{ account: 'demo-net-3', path: '/api/drafts/1/pick', body: { teamId: BOT_TEAM, pokemonEntryId: 12 } }]);
  assert.ok(clock - NOW >= MIN * 1000, 'the bot waited its delay');
  assert.ok(!posted.some((p) => p.body?.teamId === USER_TEAM));
  assert.deepEqual(posted.filter((p) => p.path.startsWith('/api/admin/pokedex/')), [
    { account: '1', path: '/api/admin/pokedex/13', body: { tier: 'Untiered' } },
  ], 'the mon the nets cannot field leaves the pool');
});

test('pool mons outside the draft universe or with no Dex species are unplayable', () => {
  const species = [{ Id: 'zeraora' }, { Id: 'zeraoramega' }];
  const speciesIndex = (entry) => {
    const index = species.findIndex((s) => s.Id === entry.name);
    if (index < 0) throw new Error(`no species for ${entry.name}`);
    return index;
  };
  const entries = [
    { id: 1, name: 'zeraora', tier: 'S' },
    { id: 2, name: 'zeraoramega', tier: 'A' },
    { id: 3, name: 'missingno', tier: 'C' },
    { id: 4, name: 'zeraoramega', tier: 'Untiered' },
  ];
  assert.deepEqual(unplayableEntries(entries, new Set(['zeraora']), species, speciesIndex).map((e) => e.id), [2, 3]);
});

test('a second bot due in the same poll acts on the draft as it stands after the first pick', async () => {
  const user = { DiscordId: '1', Name: 'Coach' };
  const manifest = { Bots: [3, 4, 5, 6, 7, 8, 9] };
  const OTHER_BOT_TEAM = 3;
  const posted = [];
  const pool = [{ name: 'a', tier: 'S', pokemonEntryId: 11 }, { name: 'b', tier: 'S', pokemonEntryId: 12 }];
  const teams = [
    { id: USER_TEAM, coachId: '1', skipsRemaining: 5 },
    { id: BOT_TEAM, coachId: 'demo-net-3', skipsRemaining: 5 },
    { id: OTHER_BOT_TEAM, coachId: 'demo-net-4', skipsRemaining: 5 },
  ];
  const pokedex = [];
  const picked = () => posted.filter((p) => p.path.endsWith('/pick'));
  const draft = () => {
    const taken = picked().map((p) => p.body.pokemonEntryId);
    const left = pool.filter((mon) => !taken.includes(mon.pokemonEntryId));
    const done = picked().length === 2;
    return {
      id: 1, leagueId: 1, state: done ? 'Complete' : 'Running', pickTimerSeconds: TIMER,
      order: [USER_TEAM, BOT_TEAM, OTHER_BOT_TEAM], teams,
      picks: picked().map((p) => ({ teamId: p.body.teamId, ...pool.find((mon) => mon.pokemonEntryId === p.body.pokemonEntryId) })),
      onClock: [
        ...(picked().some((p) => p.body.teamId === BOT_TEAM) ? [] : [{ position: 1, teamId: BOT_TEAM, secondsRemaining: 0, offered: left }]),
        { position: 2, teamId: OTHER_BOT_TEAM, secondsRemaining: 0, offered: left },
      ],
    };
  };
  const api = {
    mint: async () => {},
    call: async (account, method, path, body) => {
      if (method === 'GET' && path === '/api/drafts') return [{ id: 1 }];
      if (method === 'GET' && path === '/api/pool') return pool;
      if (method === 'GET' && path === '/api/admin/pokedex') return pokedex;
      if (method === 'GET') return draft();
      posted.push({ account: account.id, path, body });
      return {};
    },
  };
  const session = {
    Request: async (message) => (message.Op === 'League'
      ? { Entries: [{ Id: 'a', Tier: 0 }, { Id: 'b', Tier: 0 }] }
      : { Entry: message.Options[0] }),
  };
  const species = [{ Id: 'a' }, { Id: 'b' }];
  const universe = new Set(['a', 'b']);
  const driver = createDraftDriver({
    api,
    config: { CoachCount: 8, Weeks: 7, PickTimerSeconds: TIMER, BotDelayMinSeconds: MIN, BotDelayMaxSeconds: MAX, DraftPollSeconds: 2 },
    user,
    manifest,
    session,
    species,
    universe,
    speciesIndex: (mon) => species.findIndex((s) => s.Id === mon.name),
    sleep: async () => {},
    random: () => 0,
    now: () => NOW,
  });
  await driver.run();
  assert.deepEqual(picked().map((p) => p.body.pokemonEntryId), [11, 12], 'the second bot is not offered the mon the first just took');
});
