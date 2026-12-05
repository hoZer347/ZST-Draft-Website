'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

function rulesetPage({ admin = true, impersonating = false, visitor = false, signedOut = false } = {}) {
  const page = loadPage();
  const auth = page.evaluate('Auth');
  auth.user = () => (signedOut ? null : { username: 'coach', isAdmin: admin });
  auth.impersonator = () => (impersonating ? { username: 'admin' } : null);
  auth.isVisitor = () => visitor;
  auth.authFetch = async () => ({ ok: true, status: 200, json: async () => [] });
  page.evaluate('syncAdminTabs()');
  page.evaluate("showView('ruleset')");
  const $ = (id) => page.document.getElementById(id);
  return { page, $ };
}

const seasonTabs = ({ page }) =>
  page.document.querySelector('.tab-group--season').querySelectorAll('.tab').map((t) => t.dataset.view);
const tab = ({ page }, view) => page.document.querySelector(`.tab[data-view="${view}"]`);

test('the Ruleset tab sits in the season group between Reroll and Teambuilder', () => {
  const tabs = seasonTabs(rulesetPage());

  const at = tabs.indexOf('ruleset');
  assert.equal(tabs[at - 1], 'reroll');
  assert.equal(tabs[at + 1], 'teambuilder');
});

test('an admin sees the Ruleset tab and opens its empty panel', () => {
  const view = rulesetPage();

  assert.equal(tab(view, 'ruleset').hidden, false);
  assert.equal(tab(view, 'ruleset').textContent, 'Ruleset');
  assert.equal(view.$('view-ruleset').hidden, false);
  assert.equal(view.$('view-draft').hidden, true);
  assert.equal(tab(view, 'ruleset').classList.contains('active'), true);
});

for (const [who, options] of [
  ['a coach', { admin: false }],
  ['an admin viewing as someone else', { impersonating: true }],
  ['a visitor', { visitor: true }],
  ['a signed-out page', { signedOut: true }],
])
  test(`the Ruleset tab is hidden from ${who}, and asking for it opens the draft`, () => {
    const view = rulesetPage(options);

    assert.equal(tab(view, 'ruleset').hidden, true);
    assert.equal(view.$('view-ruleset').hidden, true);
    assert.equal(view.$('view-draft').hidden, false);
  });

test('a saved Ruleset tab from an admin session does not open for a coach', () => {
  const view = rulesetPage({ admin: false });
  view.page.evaluate("localStorage.setItem('activeTab', 'ruleset')");

  view.page.evaluate("showView(readActiveTab())");

  assert.equal(view.$('view-ruleset').hidden, true);
  assert.equal(view.$('view-draft').hidden, false);
});

test('the Teambuilder tab carries an external-link icon named for screen readers', () => {
  const builder = tab(rulesetPage(), 'teambuilder');
  const icon = builder.querySelector('svg');

  assert.ok(icon, 'the tab has an icon');
  assert.equal(icon.classList.contains('tab-external'), true);
  assert.equal(icon.getAttribute('role'), 'img');
  assert.equal(icon.getAttribute('aria-label'), '(opens in a new tab)');
  assert.equal(builder.textContent, 'Teambuilder');
});

test('no other tab carries the external-link icon', () => {
  const view = rulesetPage();

  const marked = view.page.document.querySelectorAll('.tab-external').map((icon) => icon.closest('.tab').dataset.view);
  assert.deepEqual(marked, ['teambuilder']);
});
