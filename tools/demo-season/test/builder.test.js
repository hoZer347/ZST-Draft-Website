'use strict';

const assert = require('node:assert/strict');
const { test } = require('node:test');

const { CreateIndex, ExportSet, HiddenPowerTypes, MapRoster, MovesWithHiddenPower, ParseEntryIds } = require('../lib/builder');

const LEAGUE_INC = 'static constexpr const char* EntryIds[EntryCount] = { "bulbasaur", "venusaurmega", "rotomwash" };';

test('entry ids are read from the compiled draft universe', () => {
  assert.deepEqual(ParseEntryIds(LEAGUE_INC), ['bulbasaur', 'venusaurmega', 'rotomwash']);
  assert.throws(() => ParseEntryIds('nothing here'), /EntryIds/);
});

test('roster mons map by slug, then name, and unknown ones are reported and dropped', () => {
  const index = CreateIndex(ParseEntryIds(LEAGUE_INC), []);
  const warnings = [];
  const entries = MapRoster([
    { name: 'Rotom-Wash', slug: 'rotom-wash' },
    { name: 'M-Venusaur', slug: 'venusaur-mega' },
    { name: 'Missingno', slug: 'missingno' },
  ], index, (line) => warnings.push(line));
  assert.deepEqual(entries, [2, 1]);
  assert.deepEqual(warnings, ['no draft entry for Missingno']);
});

test('a set exports as a level 50 Showdown paste', () => {
  const paste = { Name: 'Rotom-Wash', Item: 'Leftovers', Ability: 'Levitate', Nature: 'Bold', Evs: [{ Stat: 'HP', Value: 32 }, { Stat: 'Def', Value: 32 }], Moves: ['Hydro Pump', 'Volt Switch'] };
  assert.equal(ExportSet(paste, paste.Moves), [
    'Rotom-Wash @ Leftovers', 'Ability: Levitate', 'Level: 50', 'EVs: 32 HP / 32 Def', 'Bold Nature', '- Hydro Pump', '- Volt Switch',
  ].join('\n'));
  assert.equal(ExportSet({ ...paste, Item: '', Ability: '', Evs: [] }, []).split('\n')[0], 'Rotom-Wash');
});

test('Hidden Power carries its type', () => {
  const types = HiddenPowerTypes({ Types: ['Normal', 'Fire', 'Water', 'Dark', 'Fairy'] });
  assert.deepEqual(types, ['Dark', 'Fire', 'Water']);
  assert.deepEqual(MovesWithHiddenPower({ HpType: 1 }, { Moves: ['Hidden Power', 'Surf'] }, types), ['Hidden Power [Fire]', 'Surf']);
});
