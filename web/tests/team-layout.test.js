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

test('the team columns keep their full width and wrap into one tower instead of squeezing', () => {
  const body = rule('.team-body');
  const col = rule('.tm-col');
  assert.equal(body.display, 'flex');
  assert.equal(body['flex-wrap'], 'wrap');
  assert.equal(col.flex, '0 1 var(--tm-col)');
  assert.equal(col['max-width'], undefined);
  assert.equal(rule('.team-page')['--tm-col'], '440px');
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
