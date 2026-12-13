'use strict';

const assert = require('node:assert/strict');
const { test } = require('node:test');

const { botAccount } = require('../lib/coaches');
const { assignSides, createSeasonDriver, groupRounds, isFinished, netName, nextRound, reservedMatchIds } = require('../lib/season');

const USER = 1;
const PENDING = 'Pending';
const WIN = 'HomeWin';

function match(id, week, home, away, result = PENDING, playoffRound = null) {
  return { id, week, homeTeamId: home, awayTeamId: away, result, playoffRound };
}

const SEASON = [
  match(1, 1, USER, 2),
  match(2, 1, 3, 4),
  match(3, 2, USER, 3),
  match(4, 2, 2, 4),
  match(5, 8, USER, 4, WIN, 1),
  match(6, 8, USER, 4, PENDING, 1),
  match(7, 9, USER, 3, PENDING, 2),
];

test('exactly the user week 1 match and their first playoff series are theirs', () => {
  assert.deepEqual([...reservedMatchIds(SEASON, USER, 1)].sort(), [1, 5, 6]);
});

test('rounds run in week order with playoffs after the regular season', () => {
  assert.deepEqual(groupRounds(SEASON).map((round) => round.matches.map((m) => m.id)), [[1, 2], [3, 4], [5, 6], [7]]);
});

test('the next round skips reserved and recorded matches', () => {
  const reserved = reservedMatchIds(SEASON, USER, 1);
  assert.deepEqual(nextRound(SEASON, reserved).matches.map((m) => m.id), [2]);
  const weekOneDone = SEASON.map((m) => (m.id === 2 ? { ...m, result: WIN } : m));
  assert.deepEqual(nextRound(weekOneDone, reserved).matches.map((m) => m.id), [3, 4]);
});

test('the net plays the user side in their other matches, and a held bot is always the one challenged', () => {
  assert.deepEqual(assignSides(SEASON[2], { userTeamId: USER, heldTeamIds: new Set() }), { Challenger: USER, Target: 3, Net: true });
  assert.deepEqual(assignSides(SEASON[3], { userTeamId: USER, heldTeamIds: new Set([2]) }), { Challenger: 4, Target: 2, Net: false });
  assert.deepEqual(assignSides(SEASON[3], { userTeamId: USER, heldTeamIds: new Set() }), { Challenger: 2, Target: 4, Net: false });
});

test('the net name stays within Showdown length and differs from the user', () => {
  assert.equal(netName('.hozer'), '.hozer Net');
  const long = netName('A very long coach name');
  assert.equal(long.length, 18);
  assert.ok(long.endsWith(' Net'));
});

test('the season ends only once playoffs exist and nothing is pending', () => {
  assert.equal(isFinished(SEASON), false);
  assert.equal(isFinished(SEASON.filter((m) => m.playoffRound === null).map((m) => ({ ...m, result: WIN }))), false);
  assert.equal(isFinished(SEASON.map((m) => ({ ...m, result: WIN }))), true);
});

test('the driver reads the schedule as the site serves it (camelCase) and plays the bot match', async () => {
  const home = botAccount(3);
  const away = botAccount(5);
  const matches = [match(10, 1, 2, 3), match(11, 8, 2, 3, WIN, 1)];
  const sched = {
    myTeamId: USER,
    teams: [
      { id: USER, coachId: 'user' },
      { id: 2, coachId: home.id },
      { id: 3, coachId: away.id },
    ],
    matches,
  };
  const challenges = [];
  const bot = (name) => ({
    expect: () => {},
    forget: () => {},
    challenge: async (target) => {
      challenges.push([name, target]);
      matches[0] = { ...matches[0], result: WIN };
      return 'room';
    },
  });
  const driver = createSeasonDriver({
    api: { call: async () => ({ ...sched, matches: [...matches] }), getPublic: async () => ({ found: true, mons: [] }) },
    admin: {},
    config: { Concurrency: 1, UserRegularWeek: 1, BotAttempts: 1, ReportWaitSeconds: 1, SchedulePollSeconds: 0 },
    user: { Name: 'Coach' },
    manifest: { Best: 1 },
    builder: { BuildTeam: async () => '' },
    bots: { get: async (name) => bot(name) },
    toId: (name) => name.toLowerCase(),
    formats: { Sim: 'sim', League: 'league' },
    pack: (text) => text,
    leagueId: 1,
    sleep: async () => {},
  });
  assert.deepEqual(await driver.run(), { Stopped: false });
  assert.deepEqual(challenges, [[home.name, away.name]]);
});
