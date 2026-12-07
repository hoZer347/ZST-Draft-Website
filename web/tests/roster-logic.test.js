'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { MARK_ME, MARK_NEXT, nextOpponentId, rosterMark } = require('../roster-logic.js');

const MY_TEAM = 1;
const ME = 'me-id';
const ALICE = 'alice-id';
const BOB = 'bob-id';
const TEAMS = [
  { id: MY_TEAM, coachId: ME, name: 'me' },
  { id: 2, coachId: ALICE, name: 'alice' },
  { id: 3, coachId: BOB, name: 'bob' },
];

const match = (id, week, homeTeamId, awayTeamId, played, extra = {}) =>
  ({ id, week, homeTeamId, awayTeamId, played, mine: homeTeamId === MY_TEAM || awayTeamId === MY_TEAM, ...extra });

const schedule = (matches, myTeamId = MY_TEAM) => ({ myTeamId, teams: TEAMS, matches });

test('the next opponent is the other side of your earliest unplayed game', () => {
  const games = [match(5, 2, 3, MY_TEAM, false), match(4, 1, MY_TEAM, 2, true), match(6, 2, MY_TEAM, 2, false)];
  assert.equal(nextOpponentId(schedule(games)), BOB);
});

test('games in the same week go by id', () => {
  const games = [match(9, 1, MY_TEAM, 3, false), match(8, 1, 2, MY_TEAM, false)];
  assert.equal(nextOpponentId(schedule(games)), ALICE);
});

test('a playoff game is next once the regular season is played', () => {
  const games = [match(1, 1, MY_TEAM, 2, true), match(2, 2, 3, MY_TEAM, false, { round: 'Final' })];
  assert.equal(nextOpponentId(schedule(games)), BOB);
});

test('other coaches\' games never count', () => {
  assert.equal(nextOpponentId(schedule([match(1, 1, 2, 3, false)])), null);
});

test('no next opponent once your games are played, without a team or without a schedule', () => {
  assert.equal(nextOpponentId(schedule([match(1, 1, MY_TEAM, 2, true)])), null);
  assert.equal(nextOpponentId(schedule([match(1, 1, MY_TEAM, 2, false)], null)), null);
  assert.equal(nextOpponentId(null), null);
  assert.equal(nextOpponentId({ myTeamId: MY_TEAM }), null);
});

test('an opponent missing from the teams is no opponent', () => {
  assert.equal(nextOpponentId({ myTeamId: MY_TEAM, teams: [], matches: [match(1, 1, MY_TEAM, 2, false)] }), null);
});

test('your row is marked you and your next opponent\'s is marked next', () => {
  const marks = { me: ME, next: BOB };
  assert.equal(rosterMark(ME, marks), MARK_ME);
  assert.equal(rosterMark(BOB, marks), MARK_NEXT);
  assert.equal(rosterMark(ALICE, marks), null);
});

test('no marks without you or a next opponent', () => {
  const marks = { me: null, next: null };
  assert.equal(rosterMark(ME, marks), null);
  assert.equal(rosterMark(BOB, marks), null);
  assert.equal(rosterMark(null, { me: ME, next: BOB }), null);
});
