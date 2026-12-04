'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { CURRENT_SEASON, ALL_SEASONS, seasonOptions, statsPath, draftStatsPath, statsKey } = require('../season-logic.js');

// Shaped like GET /api/seasons: newest first, the newest flagged current.
const seasons = [
  { id: 3, name: 'ZST 6', current: true },
  { id: 2, name: 'ZST 5', current: false },
  { id: 1, name: 'ZST 4', current: false },
];

test('options run current, then each past season newest first, then All', () => {
  assert.deepEqual(seasonOptions(seasons), [
    { value: CURRENT_SEASON, label: 'Current (ZST 6)' },
    { value: '2', label: 'ZST 5' },
    { value: '1', label: 'ZST 4' },
    { value: ALL_SEASONS, label: 'All' },
  ]);
});

test('a single season offers only Current and All', () => {
  assert.deepEqual(seasonOptions([{ id: 1, name: 'ZST 4', current: true }]).map((o) => o.label),
    ['Current (ZST 4)', 'All']);
});

test('no seasons still offers All', () => {
  assert.deepEqual(seasonOptions([]), [{ value: ALL_SEASONS, label: 'All' }]);
});

test('the current season with playoffs needs no parameters', () => {
  assert.equal(statsPath(CURRENT_SEASON, true), '/api/stats');
});

test('a past season and All pass the season', () => {
  assert.equal(statsPath('2', true), '/api/stats?season=2');
  assert.equal(statsPath(ALL_SEASONS, true), '/api/stats?season=all');
});

test('leaving playoffs out passes playoffs=false', () => {
  assert.equal(statsPath(CURRENT_SEASON, false), '/api/stats?playoffs=false');
  assert.equal(statsPath('2', false), '/api/stats?season=2&playoffs=false');
});

test('each season and playoff choice caches apart', () => {
  const keys = new Set([CURRENT_SEASON, '2', ALL_SEASONS].flatMap((s) => [statsKey(s, true), statsKey(s, false)]));
  assert.equal(keys.size, 6);
});

test('draft stats for the current season need no parameters', () => {
  assert.equal(draftStatsPath(CURRENT_SEASON), '/api/draft-stats');
});

test('draft stats for a past season and for All pass the season', () => {
  assert.equal(draftStatsPath('7'), '/api/draft-stats?season=7');
  assert.equal(draftStatsPath(ALL_SEASONS), '/api/draft-stats?season=all');
});
