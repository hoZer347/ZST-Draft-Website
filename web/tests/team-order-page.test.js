'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const OWNER = 'owner-id';

const settled = () => new Promise((resolve) => setImmediate(resolve));

const mon = (name, tier, pickNumber) => ({
  pickId: pickNumber, pickNumber, name, tier, type1: 'Normal', type2: null,
  ability1: 'Run Away', ability2: null, hiddenAbility: null,
  hp: 50, atk: 50, def: 50, spAtk: 50, spDef: 50, speed: 50, stats: null,
});

const SHUFFLED = [
  mon('Cmon', 'C', 9), mon('Amon', 'A', 2), mon('Smon', 'S', 1),
  mon('Bmon2', 'B', 7), mon('Bmon1', 'B', 4), mon('Amon2', 'A', 5),
];
const DRAFT_ORDER = ['Smon', 'Amon', 'Amon2', 'Bmon1', 'Bmon2', 'Cmon'];

test('the cards sit straight in the team body in draft order, for the CSS columns to flow', async () => {
  const page = loadPage();
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  page.evaluate('Auth').authFetch = async (path) => ({
    ok: true,
    status: 200,
    json: async () => (/\/team$/.test(path)
      ? { discordId: OWNER, username: OWNER, banner: null, mons: SHUFFLED }
      : []),
  });
  await page.evaluate(`openTeam(${JSON.stringify(OWNER)})`);
  await settled();
  const body = page.document.getElementById('team-body');
  assert.ok(body.children.every((child) => child.className.split(' ')[0] === 'tm-card'));
  assert.deepEqual(body.children.map((card) => card.querySelector('.tm-name-text').textContent), DRAFT_ORDER);
});
