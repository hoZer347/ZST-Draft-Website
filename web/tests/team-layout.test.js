'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const assert = require('node:assert/strict');

const CSS = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8');

// The declarations of the top-level rule whose selector is exactly `selector`.
function rule(selector) {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = new RegExp(`(?:^|\\n)${escaped}\\s*\\{([^}]*)\\}`).exec(CSS);
  assert.ok(match, `no rule for ${selector}`);
  return Object.fromEntries(match[1].split(';').map((d) => d.trim()).filter(Boolean).map((d) => {
    const at = d.indexOf(':');
    return [d.slice(0, at).trim(), d.slice(at + 1).trim()];
  }));
}

test('the cards flow into as many draft-order columns as the width holds', () => {
  const body = rule('.team-body');
  assert.equal(body.columns, 'var(--tm-col)');
  assert.equal(rule('.team-body > .tm-card')['break-inside'], 'avoid');
  assert.doesNotMatch(CSS, /\.tm-col\b/);
});

// A 940px browser window leaves about 900px of page beside the browser's own side
// bar; two card columns must still sit beside the player list a bit narrower.
const TWO_ACROSS_VIEWPORT = 860;
const SCROLLBAR = 17;

test('two card columns fit beside the player list in a narrow window', () => {
  const px = (value) => Number(value.match(/^(\d+)px$/)[1]);
  const page = rule('.team-page');
  const side = Number(rule('#team-roster').flex.match(/(\d+)px$/)[1]);
  const needed = 2 * px(page.padding) + SCROLLBAR + side + px(rule('.team-page .layout').gap)
    + 2 * px(page['--tm-col']) + px(rule('.team-body')['column-gap']);
  assert.ok(needed <= TWO_ACROSS_VIEWPORT, `two columns need ${needed}px`);
});

test('the roster moves above the cards once a column no longer fits beside it', () => {
  const layout = rule('.team-page .layout');
  assert.equal(layout.display, 'flex');
  assert.equal(layout['flex-wrap'], 'wrap');
  assert.equal(rule('.team-body')['min-width'], 'min(100%, var(--tm-col))');
  assert.match(rule('#team-roster').flex, /^1 0 \d+px$/);
});

test('no media query fixes the team columns by viewport width', () => {
  assert.doesNotMatch(CSS, /\.team-body\s*\{[^}]*grid-template-columns/);
});
