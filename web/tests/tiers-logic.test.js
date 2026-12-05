'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const {
  UNTIERED, TIER_CHOICES, POOL_TIERS, tiersSearchKey, tiersSearchTerms, tiersMatches, tiersTierMatches, tiersRowClass, tiersChoiceDisabled,
} = require('../tiers-logic.js');

test('the choices run X, S to C, then bad and untiered', () => {
  assert.deepEqual(TIER_CHOICES.map((c) => c.value), ['X', 'S', 'A', 'B', 'C', 'Z', UNTIERED]);
  assert.deepEqual(TIER_CHOICES.map((c) => c.label), ['X', 'S', 'A', 'B', 'C', 'Z', '?']);
  assert.deepEqual(POOL_TIERS, ['S', 'A', 'B', 'C']);
});

const matches = (name, query) => tiersMatches(tiersSearchKey(name), tiersSearchTerms(query));

test('a blank search matches every mon', () => {
  for (const query of ['', '   ', undefined, ',', ' , ,, '])
    assert.equal(matches('Gengar', query), true, JSON.stringify(query));
});

test('search matches any part of the name, ignoring case and outer spaces', () => {
  assert.equal(matches('M-Darkrai', 'DARK'), true);
  assert.equal(matches('M-Darkrai', ' m-d '), true);
  assert.equal(matches('Gengar', 'gar'), true);
  assert.equal(matches('Gengar', 'mew'), false);
});

test('comma separated entries match a mon that contains any of them', () => {
  const names = ['Lugia', 'Ho-Oh', 'Latios', 'Latias', 'M-Latios', 'M-Latias', 'Palatine', 'Gengar'];
  const listed = (query) => names.filter((n) => matches(n, query));
  assert.deepEqual(listed('Lugia, Ho-oh'), ['Lugia', 'Ho-Oh']);
  assert.deepEqual(listed('Lat, Lugia'), ['Lugia', 'Latios', 'Latias', 'M-Latios', 'M-Latias', 'Palatine']);
});

test('empty entries never match everything', () => {
  assert.deepEqual(tiersSearchTerms('Lugia, Ho-oh,'), ['lugia', 'hooh']);
  assert.deepEqual(tiersSearchTerms('Lugia,,Ho-oh'), ['lugia', 'hooh']);
  assert.equal(matches('Gengar', 'Lugia, Ho-oh,'), false);
  assert.equal(matches('Gengar', 'Lugia,,Ho-oh'), false);
  assert.equal(matches('Gengar', 'Lugia, -'), false);
});

test('punctuation, spacing, accents and case never decide a match', () => {
  assert.equal(matches('Ho-Oh', 'hooh'), true);
  assert.equal(matches('Ho-Oh', 'HO OH'), true);
  assert.equal(matches('Mr. Mime', 'mr mime'), true);
  assert.equal(matches('Flabébé', 'flabebe'), true);
  assert.equal(matches('Farfetch’d', "farfetch'd"), true);
});

test('only pool tiers colour the row', () => {
  for (const tier of POOL_TIERS) assert.equal(tiersRowClass(tier), `tiers-row tier-entry tier--${tier}`);
  for (const tier of ['X', 'Z', UNTIERED]) assert.equal(tiersRowClass(tier), 'tiers-row tier-entry');
});

test('a drafted mon cannot leave the pool', () => {
  const drafted = { drafted: true };
  for (const tier of POOL_TIERS) assert.equal(tiersChoiceDisabled(drafted, tier), false);
  for (const tier of ['X', 'Z', UNTIERED]) assert.equal(tiersChoiceDisabled(drafted, tier), true);
});

test('an undrafted mon can take any tier', () => {
  for (const { value } of TIER_CHOICES) assert.equal(tiersChoiceDisabled({ drafted: false }, value), false);
});

test('a frozen season takes no tier at all', () => {
  for (const { value } of TIER_CHOICES) assert.equal(tiersChoiceDisabled({ drafted: false, frozen: true }, value), true);
});

test('no picked tier matches every tier', () => {
  for (const c of TIER_CHOICES) assert.equal(tiersTierMatches(c.value, new Set()), true, c.value);
});

test('picked tiers match only themselves', () => {
  const picked = new Set(['X', UNTIERED]);
  assert.deepEqual(TIER_CHOICES.map((c) => c.value).filter((t) => tiersTierMatches(t, picked)), ['X', UNTIERED]);
});
