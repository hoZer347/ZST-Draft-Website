'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const assert = require('node:assert/strict');

const CSS = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8')
  .replace(/\/\*[\s\S]*?\*\//g, '');
const MEDIA = /@media([^{]*)\{((?:[^{}]*\{[^}]*\})*)\s*\}/g;

// Every rule as { media, selectors, body }, media '' outside a media query.
function rules() {
  const out = [];
  const collect = (text, media) => {
    for (const [, selectors, body] of text.matchAll(/([^{}]+)\{([^}]*)\}/g))
      out.push({ media, selectors: selectors.split(',').map((s) => s.trim()), body });
  };
  for (const [, query, inner] of CSS.matchAll(MEDIA)) collect(inner, query.trim());
  collect(CSS.replace(MEDIA, ''), '');
  return out;
}

function opacity(selector, media = '') {
  let value = null;
  for (const r of rules()) {
    if (r.media !== media || !r.selectors.includes(selector)) continue;
    const m = r.body.match(/(?:^|;)\s*opacity\s*:\s*([^;]+)/);
    if (m) value = m[1].trim();
  }
  return value;
}

// Upload and remove buttons sit over a picture; they appear only while the mouse is
// on it (or a key has focus inside it), and always on touch screens with no hover.
for (const [tools, holder] of [['.team-banner-tools', '.team-banner-media'], ['.tm-sprite-tools', '.tm-top']]) {
  test(`${tools} stay hidden until ${holder} is hovered or focused, and show on touch screens`, () => {
    assert.equal(opacity(tools), '0');
    assert.equal(opacity(`${holder}:hover ${tools}`), '1');
    assert.equal(opacity(`${holder}:focus-within ${tools}`), '1');
    assert.equal(opacity(tools, '(hover: none)'), '1');
  });
}
