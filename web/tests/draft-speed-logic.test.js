'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { turnDuration, drafterOrder } = require('../draft-speed-logic.js');

const MINUTE = 60;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

test('under a minute reads in seconds', () => {
  assert.equal(turnDuration(0), '0s');
  assert.equal(turnDuration(44.6), '45s');
});

test('under an hour reads in whole minutes', () => {
  assert.equal(turnDuration(MINUTE), '1m');
  assert.equal(turnDuration(34 * MINUTE + 20), '34m');
});

test('a minute count that rounds up to an hour reads as hours', () => {
  assert.equal(turnDuration(HOUR - 10), '1h 00m');
});

test('hours carry zero padded minutes', () => {
  assert.equal(turnDuration(2 * HOUR + 5 * MINUTE), '2h 05m');
});

test('a day or more reads in days and padded hours', () => {
  assert.equal(turnDuration(DAY - 10), '1d 00h');
  assert.equal(turnDuration(DAY + 3 * HOUR), '1d 03h');
});

test('a negative time clamps to zero', () => {
  assert.equal(turnDuration(-5), '0s');
});

test('fastest first keeps the server order and ranks from one', () => {
  const ranked = drafterOrder([{ name: 'a' }, { name: 'b' }, { name: 'c' }], false);
  assert.deepEqual(ranked.map((d) => [d.rank, d.name]), [[1, 'a'], [2, 'b'], [3, 'c']]);
});

test('slowest first reverses the list but keeps each rank', () => {
  const ranked = drafterOrder([{ name: 'a' }, { name: 'b' }, { name: 'c' }], true);
  assert.deepEqual(ranked.map((d) => [d.rank, d.name]), [[3, 'c'], [2, 'b'], [1, 'a']]);
});

test('no drafters is an empty list', () => {
  assert.deepEqual(drafterOrder(undefined, true), []);
});
