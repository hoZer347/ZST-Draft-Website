'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

function advancedPage({ admin = false } = {}) {
  const page = loadPage();
  const auth = page.evaluate('Auth');
  auth.user = () => ({ username: 'coach', isAdmin: admin });
  auth.impersonator = () => null;
  auth.isVisitor = () => false;
  auth.authFetch = async () => ({ ok: true, status: 200, json: async () => [] });
  page.evaluate('syncAdminTabs()');
  const $ = (id) => page.document.getElementById(id);
  const tab = page.document.querySelector('.tab[data-view="advanced"]');
  return { page, $, tab };
}

const infoTabs = (page) =>
  page.document.querySelector('.tab-group--info').querySelectorAll('.tab').map((t) => t.dataset.view);

test('the Advanced tab is the last tab of the info group, after Tiering', () => {
  const { page } = advancedPage();

  const tabs = infoTabs(page);
  assert.equal(tabs.at(-1), 'advanced');
  assert.equal(tabs.at(-2), 'tiers');
});

test('the Advanced tab is the last tab in the whole bar', () => {
  const { page } = advancedPage();

  assert.equal(page.document.getElementById('tabs').querySelectorAll('.tab').at(-1).dataset.view, 'advanced');
});

for (const admin of [false, true])
  test(`${admin ? 'an admin' : 'a coach'} sees the Advanced tab and opens its panel`, () => {
    const { page, $, tab } = advancedPage({ admin });

    page.evaluate("showView('advanced')");

    assert.equal(tab.hidden, false);
    assert.equal(tab.textContent, 'Advanced');
    assert.equal(tab.classList.contains('active'), true);
    assert.equal($('view-advanced').hidden, false);
    assert.equal($('view-draft').hidden, true);
  });

test('clicking the Advanced tab opens its panel and is remembered for the next visit', () => {
  const { page, $, tab } = advancedPage();

  tab.onclick();

  assert.equal($('view-advanced').hidden, false);
  assert.equal(page.evaluate('readActiveTab()'), 'advanced');
});

test('a saved Advanced tab reopens it', () => {
  const { page, $ } = advancedPage();
  page.evaluate("localStorage.setItem('activeTab', 'advanced')");

  page.evaluate('showView(readActiveTab())');

  assert.equal($('view-advanced').hidden, false);
});

test('leaving the Advanced tab hides its panel', () => {
  const { page, $ } = advancedPage();
  page.evaluate("showView('advanced')");

  page.evaluate("showView('stats')");

  assert.equal($('view-advanced').hidden, true);
});
