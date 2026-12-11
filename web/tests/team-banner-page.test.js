'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const OWNER = 'owner-id';
const VISITOR = 'visitor-id';
const OWNER_NAME = 'ash';
const AVATAR = 'https://cdn.example/ash.png';
const IMAGE = '/api/banners/0123456789abcdef0123456789abcdef.webp';
const TITLE = 'Pallet Town Pistons';
const MARKUP = '<img src=x onerror=alert(1)>';
const TITLE_MAX = 60;
const SEASON = 'ZST 5';
const BANNER = `/api/players/${OWNER}/banner`;
const FORBIDDEN = 403;

const settled = () => new Promise((resolve) => setImmediate(resolve));

// The Teams page for the owner's team, as `viewer` sees it. `reply` answers banner writes.
async function teamPage({ viewer = OWNER, admin = false, banner = null, reply } = {}) {
  const page = loadPage();
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  const sent = [];
  const auth = page.evaluate('Auth');
  auth.user = () => (viewer ? { discordId: viewer, username: viewer, isAdmin: admin } : null);
  auth.authFetch = async (path, init = {}) => {
    const url = new URL(path, 'http://localhost');
    if (url.pathname.startsWith(BANNER)) {
      sent.push({ path: url.pathname, method: init.method, body: init.body });
      const { status = 200, json } = reply(url.pathname, init);
      return { ok: status < 300, status, json: async () => json };
    }
    if (/\/team$/.test(url.pathname))
      return { ok: true, status: 200, json: async () => ({ discordId: OWNER, username: OWNER_NAME, avatarUrl: AVATAR, banner, mons: [] }) };
    return { ok: true, status: 200, json: async () => [] };
  };
  page.evaluate(`viewSeason = ${JSON.stringify(SEASON)}`);
  await page.evaluate(`openTeam(${JSON.stringify(OWNER)})`);
  await settled();
  const box = page.document.getElementById('team-banner');
  return { page, sent, box, find: (selector) => box.querySelector(selector) };
}

test('an unset banner shows the coach\'s avatar and name, linked to their team', async () => {
  const { box, find } = await teamPage({ viewer: VISITOR });

  assert.equal(box.hidden, false);
  assert.equal(find('.team-banner-img'), null);
  assert.equal(find('.team-banner-avatar').querySelector('img').src, AVATAR);
  const title = find('.team-banner-title');
  assert.equal(title.textContent, OWNER_NAME);
  assert.ok(title.classList.contains('coach-link'));
  assert.equal(find('.team-banner-coach'), null);
});

test('a set banner shows its image and title, with the coach linked beneath', async () => {
  const { find } = await teamPage({ viewer: VISITOR, banner: { title: TITLE, imageUrl: IMAGE } });

  assert.equal(find('.team-banner-img').src, IMAGE);
  assert.equal(find('.team-banner-backdrop').src, IMAGE);
  assert.equal(find('.team-banner-default'), null);
  assert.equal(find('.team-banner-title').textContent, TITLE);
  assert.ok(!find('.team-banner-title').classList.contains('coach-link'));
  const coach = find('.team-banner-coach');
  assert.equal(coach.textContent, OWNER_NAME);
  assert.ok(coach.classList.contains('coach-link'));
});

test('a title is shown as text, never as markup', async () => {
  const { find } = await teamPage({ viewer: VISITOR, banner: { title: MARKUP, imageUrl: null } });

  const title = find('.team-banner-title');
  assert.equal(title.textContent, MARKUP);
  assert.equal(title.children.length, 0);
});

test('visitors and signed-out viewers get no edit controls', async () => {
  for (const viewer of [VISITOR, null]) {
    const { find } = await teamPage({ viewer, banner: { title: TITLE, imageUrl: IMAGE } });
    assert.equal(find('.team-banner-tools'), null);
    assert.equal(find('.team-banner-edit-title'), null);
  }
});

test('the owner gets upload and title controls, and remove only once an image is set', async () => {
  const unset = await teamPage();
  assert.ok(unset.find('.team-banner-upload'));
  assert.ok(unset.find('.team-banner-edit-title'));
  assert.equal(unset.find('.team-banner-remove'), null);

  const set = await teamPage({ banner: { title: null, imageUrl: IMAGE } });
  assert.ok(set.find('.team-banner-remove'));
});

test('an admin can edit another coach\'s banner', async () => {
  const { find } = await teamPage({ viewer: VISITOR, admin: true });
  assert.ok(find('.team-banner-upload'));
  assert.ok(find('.team-banner-edit-title'));
});

test('editing the title saves it on Enter and shows what the server kept', async () => {
  const view = await teamPage({ reply: () => ({ json: { title: TITLE, imageUrl: null } }) });

  view.page.fire(view.find('.team-banner-edit-title'), 'click');
  const input = view.find('.team-banner-title-input');
  assert.equal(input.maxLength, TITLE_MAX);
  assert.equal(input.value, '');
  input.value = `  ${TITLE}  `;
  view.page.fire(input, 'keydown', { key: 'Enter' });
  view.page.fire(input, 'blur');
  await settled();

  assert.equal(view.sent.length, 1);
  assert.equal(view.sent[0].path, `${BANNER}/title`);
  assert.equal(view.sent[0].method, 'PUT');
  assert.deepEqual(JSON.parse(view.sent[0].body), { title: `  ${TITLE}  ` });
  assert.equal(view.find('.team-banner-title').textContent, TITLE);
  assert.equal(view.find('.team-banner-coach').textContent, OWNER_NAME);
});

test('Escape leaves the title unchanged and sends nothing', async () => {
  const view = await teamPage({ banner: { title: TITLE, imageUrl: null }, reply: () => assert.fail('nothing should be sent') });

  view.page.fire(view.find('.team-banner-edit-title'), 'click');
  const input = view.find('.team-banner-title-input');
  assert.equal(input.value, TITLE);
  input.value = 'something else';
  view.page.fire(input, 'keydown', { key: 'Escape' });
  await settled();

  assert.equal(view.sent.length, 0);
  assert.equal(view.find('.team-banner-title').textContent, TITLE);
});

test('a picked file is uploaded as the body and the new image shown', async () => {
  const view = await teamPage({ reply: () => ({ json: { title: null, imageUrl: IMAGE } }) });
  const picked = { name: 'team.png' };

  const file = view.find('input');
  assert.equal(file.type, 'file');
  assert.equal(file.accept, 'image/png,image/jpeg,image/webp');
  file.files = [picked];
  view.page.fire(file, 'change');
  await settled();

  assert.deepEqual(view.sent.map((s) => [s.path, s.method]), [[`${BANNER}/image`, 'PUT']]);
  assert.equal(view.sent[0].body, picked);
  assert.equal(view.find('.team-banner-img').src, IMAGE);
  assert.ok(view.find('.team-banner-remove'));
});

test('removing the image goes back to the avatar', async () => {
  const view = await teamPage({ banner: { title: TITLE, imageUrl: IMAGE }, reply: () => ({ json: { title: TITLE, imageUrl: null } }) });

  view.page.fire(view.find('.team-banner-remove'), 'click');
  await settled();

  assert.deepEqual(view.sent.map((s) => [s.path, s.method]), [[`${BANNER}/image`, 'DELETE']]);
  assert.equal(view.find('.team-banner-img'), null);
  assert.equal(view.find('.team-banner-avatar').querySelector('img').src, AVATAR);
  assert.equal(view.find('.team-banner-title').textContent, TITLE);
});

test('a refused write shows the server\'s reason in the banner', async () => {
  const reason = 'Only PNG, JPEG or WebP images.';
  const view = await teamPage({ reply: () => ({ status: FORBIDDEN, json: { error: reason } }) });

  view.find('input').files = [{ name: 'x.svg' }];
  view.page.fire(view.find('input'), 'change');
  await settled();

  assert.equal(view.find('.team-banner-error').textContent, reason);
  assert.equal(view.find('.team-banner-img'), null);
});

test('closing the team page hides and empties the banner', async () => {
  const view = await teamPage({ banner: { title: TITLE, imageUrl: IMAGE } });

  view.page.evaluate('closeTeam()');

  assert.equal(view.box.hidden, true);
  assert.equal(view.box.children.length, 0);
});
