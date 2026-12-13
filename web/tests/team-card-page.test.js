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

test('the team MVP is a stamp on the card itself, not in the types or name rows', () => {
  const c = card(mon({ __mvp: true }));
  const stamp = c.querySelector('.mvp-stamp');
  assert.ok(c.children.includes(stamp));
  assert.match(stamp.textContent, /MVP/);
  assert.match(stamp.title, /^Team MVP, 1\/3 KO\/faint \(-2\)$/);
  assert.deepEqual(c.querySelector('.tm-types').children.map((n) => n.className), ['type-chip type--psychic']);
  assert.equal(c.querySelector('.tm-name').querySelector('.mvp-stamp'), null);
  assert.equal(card(mon()).querySelector('.mvp-stamp'), null);
});

// The team page's cards for `data`, in the order they render.
function renderedCards(data) {
  const page = loadPage();
  page.evaluate(`renderTeam(${JSON.stringify(data)})`);
  return page.document.getElementById('team-body').children;
}

test('the league MVP gets the red league stamp in place of the team one', () => {
  const best = mon({ pickId: 7, name: 'Gengar', stats: { ...PLAYED, k: 6, d: 1 } });
  const other = mon({ pickId: 8, name: 'Haunter', stats: { ...PLAYED, k: 2, d: 1 } });
  const [first, second] = renderedCards({ mons: [best, other], leagueMvpPickId: 7 });
  const stamps = first.querySelectorAll('.mvp-stamp');
  assert.equal(stamps.length, 1);
  assert.ok(stamps[0].classList.contains('mvp-stamp--league'));
  assert.match(stamps[0].textContent, /LEAGUE MVP/);
  assert.match(stamps[0].title, /^League MVP, 6\/1 KO\/faint \(\+5\)$/);
  assert.ok(first.classList.contains('league-mvp'));
  assert.equal(second.querySelector('.mvp-stamp'), null);
});

test('a team whose MVP is not the league MVP keeps the gold team stamp', () => {
  const [card] = renderedCards({ mons: [mon({ pickId: 7 })], leagueMvpPickId: 99 });
  const stamp = card.querySelector('.mvp-stamp');
  assert.equal(stamp.classList.contains('mvp-stamp--league'), false);
  assert.equal(card.classList.contains('league-mvp'), false);
  assert.match(stamp.textContent, /^★ MVP$/);
});

test('a rerolled-out mon that played carries its mark after the types, not in the name row', () => {
  const c = card(mon({ replaced: true }));
  assert.equal(c.querySelector('.tm-types').querySelector('.auto').textContent, 'rerolled out');
  assert.equal(c.querySelector('.tm-name').querySelector('.auto'), null);
  assert.ok(c.querySelector('.tm-battle'));
});

test('a reroll that never played carries its mark after the types', () => {
  const c = card(mon({ wasReroll: true, stats: UNPLAYED }));
  assert.equal(c.querySelector('.tm-battle'), null);
  assert.equal(c.querySelector('.tm-types').children.at(-1).textContent, 'reroll');
  assert.equal(c.querySelector('.tm-name').querySelector('.auto'), null);
});
