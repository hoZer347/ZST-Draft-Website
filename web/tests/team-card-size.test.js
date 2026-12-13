'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CSS = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8')
  .replace(/\/\*[\s\S]*?\*\//g, '');

// The declarations every rule outside a media query gives `selector`, later rules winning.
function declarations(selector) {
  const top = CSS.replace(/@media[^{]*\{(?:[^{}]*\{[^}]*\})*\s*\}/g, '');
  const out = {};
  for (const [, selectors, body] of top.matchAll(/([^{}]+)\{([^}]*)\}/g)) {
    if (!selectors.split(',').map((s) => s.trim()).includes(selector)) continue;
    for (const d of body.split(';').map((s) => s.trim()).filter(Boolean)) {
      const at = d.indexOf(':');
      out[d.slice(0, at).trim()] = d.slice(at + 1).trim();
    }
  }
  return out;
}

// Each card in a column sits below the one before, so one card a few pixels taller
// or shorter than the rest shifts every card under it out of line with its
// neighbours. Every row of the profile above the stats is one fixed line.
test('the name row has one fixed height whatever it holds and never wraps', () => {
  const name = declarations('.tm-name');
  assert.match(name.height ?? '', /^var\(--[\w-]+\)$/);
  assert.equal(name['flex-wrap'], 'nowrap');
  const text = declarations('.tm-name-text');
  assert.equal(text['white-space'], 'nowrap');
  assert.equal(text['text-overflow'], 'ellipsis');
});

test('the species sits on its own row under the name, a row every card keeps so heights match', () => {
  const species = declarations('.tm-species');
  assert.equal(species['grid-area'], 'species');
  assert.equal(species['white-space'], 'nowrap');
  assert.equal(species['text-overflow'], 'ellipsis');
  const top = declarations('.tm-top');
  const rows = (top['grid-template-rows'] ?? '').split(/\s+/);
  const areas = (top['grid-template-areas'] ?? '').match(/'[^']*'/g) ?? [];
  assert.equal(rows.length, areas.length);
  assert.match(rows[areas.indexOf("'name'")], /^var\(--[\w-]+\)$/);
  assert.match(rows[areas.indexOf("'species'")], /^var\(--[\w-]+\)$/);
});

test('the name is much bigger than the rest of the card', () => {
  const size = Number.parseInt(declarations('.tm-name')['font-size'], 10);
  assert.ok(size >= 2 * Number.parseInt(declarations('.tm-card')['--tm-text'], 10), `${size}px`);
});

test('the types row stays one pill high with the MVP pill in it', () => {
  assert.equal(declarations('.tm-types')['flex-wrap'], 'nowrap');
});

test('the abilities stay on one line', () => {
  const abilities = declarations('.tm-abilities');
  assert.equal(abilities['white-space'], 'nowrap');
  assert.equal(abilities['text-overflow'], 'ellipsis');
});

test('the MVP stamp sits tilted over the top right corner, taking no room in the card', () => {
  assert.equal(declarations('.tm-card').position, 'relative');
  const stamp = declarations('.mvp-stamp');
  assert.equal(stamp.position, 'absolute');
  assert.ok(stamp.top !== undefined && stamp.right !== undefined);
  assert.match(stamp.transform ?? '', /^rotate\(\d+deg\)$/);
  assert.equal(stamp['pointer-events'], undefined, 'the stamp keeps its tooltip');
});

test('the league MVP stamp and ring are red, the team ones gold', () => {
  assert.match(declarations('.mvp-stamp--league')['--stamp'] ?? '', /var\(--accent\)/);
  assert.match(declarations('.tm-card.league-mvp')['border-color'] ?? '', /var\(--accent\)/);
  const stamp = declarations('.mvp-stamp');
  assert.match(stamp.color, /var\(--stamp\)/);
  assert.match(stamp.border, /var\(--stamp\)/);
});

// Segoe UI's glyph box is about 1.33em tall, so any line height under normal on
// text that clips its overflow cuts off descenders such as g, j, p and y.
test('clipped one-line text keeps the font\'s full height, so descenders are never cut off', () => {
  for (const selector of ['.tm-name-text', '.tm-species', '.tm-abilities']) {
    const own = declarations(selector);
    assert.equal(own.overflow, 'hidden', selector);
    assert.equal(own['line-height'], 'normal', selector);
  }
  assert.equal(declarations('.tm-name')['line-height'], 'normal');
  const name = Number.parseInt(declarations('.tm-name')['font-size'], 10);
  assert.ok(Number.parseInt(declarations('.tm-card')['--tm-name-h'], 10) >= Math.ceil(name * 4 / 3));
});

test('the species is larger than the stats text and clear of the types row', () => {
  const species = declarations('.tm-species');
  assert.ok(Number.parseInt(species['font-size'], 10) > Number.parseInt(declarations('.tm-card')['--tm-text'], 10));
  assert.equal(species['align-self'], 'start');
  const tall = Math.ceil(Number.parseInt(species['font-size'], 10) * 4 / 3);
  assert.ok(Number.parseInt(declarations('.tm-card')['--tm-species-h'], 10) >= tall + 4, 'a clear gap under the species');
});

test('highlighted cards draw their ring inside the card, never around it', () => {
  for (const selector of ['.tm-card.mvp', '.tm-card']) {
    const shadow = declarations(selector)['box-shadow'];
    if (shadow) assert.match(shadow, /^inset\b/, `${selector} box-shadow ${shadow}`);
  }
  for (const selector of ['.tm-card.mvp', '.tm-card--replaced']) {
    const own = declarations(selector);
    for (const prop of ['border-width', 'padding', 'margin', 'outline', 'width', 'height', 'transform'])
      assert.equal(own[prop], undefined, `${selector} sets ${prop}`);
  }
});

const SHARED_TEXT = [
  '.tm-abilities', '.tm-stat', '.tm-stat-label', '.tm-stat-val', '.tm-brow',
  '.tm-brow-l', '.tm-brow-v', '.tm-brow-v.tm-brow-sub',
];

test('abilities, base stats and battle stats share one font size set once on the card', () => {
  const size = declarations('.tm-card')['--tm-text'];
  assert.match(size ?? '', /^\d+px$/);
  for (const selector of SHARED_TEXT) {
    const own = declarations(selector);
    if (own['font-size']) assert.equal(own['font-size'], 'var(--tm-text)', selector);
    assert.equal(own['font-family'], undefined, selector);
    assert.equal(own.font, undefined, selector);
  }
  for (const selector of ['.tm-abilities', '.tm-stat', '.tm-brow'])
    assert.equal(declarations(selector)['font-size'], 'var(--tm-text)', selector);
});

test('the rename box fits inside the name row', () => {
  const input = declarations('.tm-nickname-input');
  assert.equal(input['box-sizing'], 'border-box');
  assert.equal(input.height, 'var(--tm-name-h)');
  assert.match(input.padding ?? '', /^0 /);
});

test('the type pills keep their own font', () => {
  assert.equal(declarations('.type-chip')['font-size'], '10px');
});

test('cut-off abilities stay readable as the row tooltip', () => {
  const c = loadPage().evaluate(`monCard(${JSON.stringify({
    name: 'Clefairy', tier: 'B', type1: 'Fairy', type2: null,
    ability1: 'Cute Charm', ability2: 'Magic Guard', hiddenAbility: 'Friend Guard',
    hp: 70, atk: 45, def: 48, spa: 60, spd: 65, spe: 35, stats: null,
  })})`);
  const abilities = c.querySelector('.tm-abilities');
  assert.equal(abilities.title, abilities.textContent);
});

// Every card in a column is the same width, so a square portrait sized off that
// width keeps the cards the same height.
test('the portrait spans the top of the card, centred and square, above the name', () => {
  const sprite = declarations('.tm-sprite');
  assert.match(sprite.width ?? '', /^var\(--[\w-]+\)$/);
  assert.equal(sprite['aspect-ratio'], '1');
  assert.equal(sprite.height, undefined);
  assert.equal(sprite['justify-self'], 'center');
  assert.match(declarations('.tm-card')['--tm-portrait'] ?? '', /^\d+%$/);
  const areas = declarations('.tm-top')['grid-template-areas'] ?? '';
  assert.deepEqual(areas.match(/'[^']*'/g), ["'sprite'", "'name'", "'species'", "'types'", "'abilities'"]);
});

test('the name, species, types and abilities rows are centred under the portrait', () => {
  assert.equal(declarations('.tm-name')['justify-content'], 'safe center');
  assert.equal(declarations('.tm-species')['text-align'], 'center');
  assert.equal(declarations('.tm-types')['justify-content'], 'safe center');
  assert.equal(declarations('.tm-abilities')['text-align'], 'center');
});
