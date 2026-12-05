'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const {
  UNTIERED, TIER_CHOICES, POOL_TIERS, tiersMatches, tiersRowClass, tiersChoiceDisabled,
} = require('../tiers-logic.js');

test('the choices run S to C, then banned, bad and untiered', () => {
  assert.deepEqual(TIER_CHOICES.map((c) => c.value), ['S', 'A', 'B', 'C', 'X', 'Z', UNTIERED]);
  assert.deepEqual(TIER_CHOICES.map((c) => c.label), ['S', 'A', 'B', 'C', 'X', 'Z', '?']);
  assert.deepEqual(POOL_TIERS, ['S', 'A', 'B', 'C']);
});

test('a blank search matches every mon', () => {
  assert.equal(tiersMatches('gengar', ''), true);
  assert.equal(tiersMatches('gengar', '   '), true);
  assert.equal(tiersMatches('gengar', undefined), true);
});

test('search matches any part of the name, ignoring case and outer spaces', () => {
  assert.equal(tiersMatches('m-darkrai', 'DARK'), true);
  assert.equal(tiersMatches('m-darkrai', ' m-d '), true);
  assert.equal(tiersMatches('gengar', 'gar'), true);
  assert.equal(tiersMatches('gengar', 'mew'), false);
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
