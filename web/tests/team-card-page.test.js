'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const PLAYED = { gp: 3, w: 1, l: 2, k: 1, d: 3, dealt: 40, taken: 90, teamTurns: 30, activeTurns: 4 };
const UNPLAYED = { gp: 0, w: 0, l: 0, k: 0, d: 0, dealt: 0, taken: 0, teamTurns: 0, activeTurns: 0 };

const mon = (extra) => ({
  name: 'Gothorita', tier: 'C', type1: 'Psychic', type2: null, bst: 390,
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

test('the card top holds the sprite, name, types, BST and abilities side by side for the grid', () => {
  const top = card(mon()).querySelector('.tm-top');
  assert.deepEqual(classes(top), ['tm-sprite', 'tm-name', 'tm-types', 'tm-bst', 'tm-abilities']);
});

test('a rerolled-out mon that played carries its mark in the battle panel head, not the name row', () => {
  const c = card(mon({ replaced: true }));
  assert.equal(c.querySelector('.tm-name').querySelector('.auto'), null);
  assert.equal(c.querySelector('.tm-battle-head').querySelector('.auto').textContent, 'rerolled out');
});

test('a reroll that never played keeps its mark in the name row', () => {
  const c = card(mon({ wasReroll: true, stats: UNPLAYED }));
  assert.equal(c.querySelector('.tm-battle'), null);
  assert.equal(c.querySelector('.tm-name').querySelector('.auto').textContent, 'reroll');
});
