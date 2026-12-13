'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const PLAYED = { gp: 3, w: 1, l: 2, k: 1, d: 3, dealt: 40, taken: 90, teamTurns: 30, activeTurns: 4 };
const UNPLAYED = { gp: 0, w: 0, l: 0, k: 0, d: 0, dealt: 0, taken: 0, teamTurns: 0, activeTurns: 0 };

const mon = (extra) => ({
  name: 'Gothorita', tier: 'C', type1: 'Psychic', type2: null,
  ability1: 'Frisk', ability2: 'Competitive', hiddenAbility: 'Shadow Tag',
  hp: 60, atk: 45, def: 70, spa: 75, spd: 85, spe: 55,
  stats: PLAYED,
  ...extra,
});

function card(m) {
  const page = loadPage();
  return page.evaluate(`monCard(${JSON.stringify(m)})`);
}

const classes = (node) => node.children.map((child) => child.className.split(' ')[0]);

test('the card top holds the sprite, name, types and abilities, with no BST', () => {
  const top = card(mon()).querySelector('.tm-top');
  assert.deepEqual(classes(top), ['tm-sprite', 'tm-name', 'tm-types', 'tm-abilities']);
  assert.ok(!top.textContent.includes('BST'));
});

test('the card is the top across, then the base stats beside the battle panel', () => {
  assert.deepEqual(classes(card(mon())), ['tm-top', 'tm-stats', 'tm-battle']);
});

test('a mon with no games has no battle panel', () => {
  assert.deepEqual(classes(card(mon({ stats: UNPLAYED }))), ['tm-top', 'tm-stats']);
});

test('the battle panel has no games line and labels Presence and Start Avg', () => {
  const rows = card(mon()).querySelector('.tm-battle').children;
  assert.deepEqual(rows.map((r) => r.className), Array(5).fill('tm-brow'));
  const labels = rows.map((r) => r.querySelector('.tm-brow-l').textContent);
  assert.deepEqual(labels, ['W / L', 'KO / Faint', 'Dmg ratio', 'Presence', 'Start Avg']);
});

test('the team MVP badge is a pill after the types, not in the name row', () => {
  const c = card(mon({ __mvp: true }));
  assert.deepEqual(c.querySelector('.tm-types').children.map((n) => n.className), ['type-chip type--psychic', 'type-chip mvp-badge']);
  assert.equal(c.querySelector('.tm-name').querySelector('.mvp-badge'), null);
});

test('a rerolled-out mon that played carries its mark in the name row', () => {
  const c = card(mon({ replaced: true }));
  assert.equal(c.querySelector('.tm-name').querySelector('.auto').textContent, 'rerolled out');
  assert.ok(c.querySelector('.tm-battle'));
});

test('a reroll that never played keeps its mark in the name row', () => {
  const c = card(mon({ wasReroll: true, stats: UNPLAYED }));
  assert.equal(c.querySelector('.tm-battle'), null);
  assert.equal(c.querySelector('.tm-name').querySelector('.auto').textContent, 'reroll');
});
