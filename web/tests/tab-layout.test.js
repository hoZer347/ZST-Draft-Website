'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { tabsWrap } = require('../tab-layout.js');
const { loadPage } = require('./page.js');

const FIRST_ROW = 16;
const SECOND_ROW = 52;

test('tabs on one row do not wrap', () => {
  assert.equal(tabsWrap([FIRST_ROW, FIRST_ROW, FIRST_ROW]), false);
});

test('a tab pushed onto a second row wraps', () => {
  assert.equal(tabsWrap([FIRST_ROW, FIRST_ROW, SECOND_ROW]), true);
});

test('no visible tabs do not wrap', () => {
  assert.equal(tabsWrap([]), false);
});

test('the page loads the tab layout before app.js', () => {
  const page = loadPage();
  const order = page.scripts;
  assert.ok(order.includes('tab-layout.js'));
  assert.ok(order.indexOf('tab-layout.js') < order.indexOf('app.js'));
  assert.equal(typeof page.evaluate('tabsWrap'), 'function');
});

const SPLIT = 'tabs--split';

function tabsAt(page, topOf) {
  const tabs = page.document.getElementById('tabs');
  for (const tab of tabs.querySelectorAll('.tab'))
    tab.offsetTop = topOf(tab);
  return tabs;
}

test('tabs that fit on one row keep the divider', () => {
  const page = loadPage();
  const tabs = tabsAt(page, () => FIRST_ROW);
  page.evaluate('updateTabsSplit()');
  assert.equal(tabs.classList.contains(SPLIT), false);
});

test('tabs that wrap split the info tabs onto their own row', () => {
  const page = loadPage();
  const tabs = tabsAt(page, (tab) => (tab.dataset.view === 'stats' ? SECOND_ROW : FIRST_ROW));
  page.evaluate('updateTabsSplit()');
  assert.equal(tabs.classList.contains(SPLIT), true);
  tabsAt(page, () => FIRST_ROW);
  page.evaluate('updateTabsSplit()');
  assert.equal(tabs.classList.contains(SPLIT), false);
});

test('a hidden tab never counts as wrapped', () => {
  const page = loadPage();
  const tabs = tabsAt(page, (tab) => (tab.hidden ? SECOND_ROW : FIRST_ROW));
  page.evaluate('updateTabsSplit()');
  assert.equal(tabs.classList.contains(SPLIT), false);
});

test('the drawer never shrinks the divider away when its tabs overflow', () => {
  const css = require('node:fs').readFileSync(require('node:path').join(__dirname, '..', 'style.css'), 'utf8');
  const drawerDivider = /\.tab-divider \{([^}]*height: 1px[^}]*)\}/.exec(css);
  assert.ok(drawerDivider);
  assert.match(drawerDivider[1], /flex-shrink: 0/);
});

test('desktop tab titles are compact so the whole bar fits one row on narrower screens', () => {
  const css = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8');
  const tab = css.match(/^\.tab \{([^}]*)\}/m)[1];

  assert.match(tab, /padding: 5px 10px;/);
  assert.match(tab, /font-size: 13px;/);
  assert.match(css, /^\.tab-group \{[^}]*gap: 2px;/m);
  assert.match(css, /^\.tab-divider \{[^}]*margin: 3px 6px;/m);
});
