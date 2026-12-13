'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const mon = (name, tier, pickNumber) => ({
  pickNumber, name, tier, type1: 'Normal', type2: null,
  ability1: 'Run Away', ability2: null, hiddenAbility: null,
  hp: 50, atk: 50, def: 50, spa: 50, spd: 50, spe: 50, stats: null,
});

const SHUFFLED = [
  mon('Cmon', 'C', 9), mon('Amon', 'A', 2), mon('Smon', 'S', 1),
  mon('Bmon2', 'B', 7), mon('Bmon1', 'B', 4), mon('Amon2', 'A', 5),
];
const DRAFT_ORDER = ['Smon', 'Amon', 'Amon2', 'Bmon1', 'Bmon2', 'Cmon'];

test('the cards sit straight in the team body in draft order, for the CSS columns to flow', () => {
  const page = loadPage();
  page.evaluate(`renderTeam(${JSON.stringify({ mons: SHUFFLED })})`);
  const body = page.document.getElementById('team-body');
  assert.ok(body.children.every((child) => child.className.split(' ')[0] === 'tm-card'));
  assert.deepEqual(body.children.map((card) => card.querySelector('.tm-name').textContent.split(' ')[0]), DRAFT_ORDER);
});
