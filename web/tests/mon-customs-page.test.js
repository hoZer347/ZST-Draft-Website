'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const OWNER = 'owner-id';
const VISITOR = 'visitor-id';
const PICK = 41;
const SPECIES = 'Raichu';
const NICKNAME = 'Sparky';
const SPRITE = '/api/sprites/0123456789abcdef0123456789abcdef.webp';
const OTHER_SPRITE = '/api/sprites/fedcba9876543210fedcba9876543210.webp';
const MARKUP = '<b>x</b>';
const NICKNAME_MAX = 18;
const STORE_KEY = 'draft.monCustoms';
const FORBIDDEN = 403;
const PICKS = `/api/picks/${PICK}`;

const settled = () => new Promise((resolve) => setImmediate(resolve));

const mon = (extra) => ({
  pickId: PICK, name: SPECIES, tier: 'B', type1: 'Electric', type2: null, bst: 485,
  ability1: 'Static', ability2: null, hiddenAbility: 'Lightning Rod',
  hp: 60, atk: 90, def: 55, spAtk: 90, spDef: 80, speed: 110,
  nickname: null, customSprite: null, stats: null,
  ...extra,
});

// The owner's team page as `viewer` sees it, with one mon. `reply` answers pick writes.
async function teamPage({ viewer = OWNER, admin = false, m = mon(), customsOff = false, reply } = {}) {
  const page = loadPage();
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  if (customsOff) page.evaluate(`localStorage.setItem(${JSON.stringify(STORE_KEY)}, 'off')`);
  const sent = [];
  const auth = page.evaluate('Auth');
  auth.user = () => (viewer ? { discordId: viewer, username: viewer, isAdmin: admin } : null);
  auth.authFetch = async (path, init = {}) => {
    const url = new URL(path, 'http://localhost');
    if (url.pathname.startsWith(PICKS)) {
      sent.push({ path: url.pathname, method: init.method, body: init.body });
      const { status = 200, json } = reply(url.pathname, init);
      return { ok: status < 300, status, json: async () => json };
    }
    if (/\/team$/.test(url.pathname))
      return { ok: true, status: 200, json: async () => ({ discordId: OWNER, username: OWNER, banner: null, mons: [m] }) };
    return { ok: true, status: 200, json: async () => [] };
  };
  page.evaluate('el.teamCustoms.checked = monCustomsOn()');
  await page.evaluate(`openTeam(${JSON.stringify(OWNER)})`);
  await settled();
  const body = page.document.getElementById('team-body');
  const card = () => body.querySelector('.tm-card');
  return { page, sent, card, find: (selector) => card().querySelector(selector) };
}

const nameOf = (view) => view.find('.tm-name').querySelector('.tm-name-text').textContent;

test('a nickname replaces the species name, which follows underneath in brackets and italics', async () => {
  const view = await teamPage({ viewer: VISITOR, m: mon({ nickname: NICKNAME }) });

  assert.equal(nameOf(view), NICKNAME);
  const species = view.find('.tm-species');
  assert.equal(species.textContent, `(${SPECIES})`);
  assert.equal(species.querySelector('i').textContent, SPECIES);
  const top = view.find('.tm-top');
  assert.equal(top.children[top.children.indexOf(view.find('.tm-name')) + 1], species);
});

test('without a nickname the species shows alone', async () => {
  const view = await teamPage({ viewer: VISITOR });

  assert.equal(nameOf(view), SPECIES);
  assert.equal(view.find('.tm-species'), null);
});

test('a nickname is shown as text, never as markup', async () => {
  const view = await teamPage({ viewer: VISITOR, m: mon({ nickname: MARKUP }) });

  const text = view.find('.tm-name').querySelector('.tm-name-text');
  assert.equal(text.textContent, MARKUP);
  assert.equal(text.children.length, 0);
});

test('a custom sprite replaces the stock one', async () => {
  const view = await teamPage({ viewer: VISITOR, m: mon({ customSprite: SPRITE }) });

  assert.equal(view.find('.tm-sprite').src, SPRITE);
});

test('with the toggle off, nicknames, sprites and their controls are hidden', async () => {
  const view = await teamPage({ customsOff: true, m: mon({ nickname: NICKNAME, customSprite: SPRITE }) });

  assert.equal(nameOf(view), SPECIES);
  assert.equal(view.find('.tm-species'), null);
  assert.notEqual(view.find('.tm-sprite').src, SPRITE);
  assert.equal(view.find('.tm-edit-nickname'), null);
  assert.equal(view.find('.tm-sprite-tools'), null);
});

test('flipping the toggle re-renders the open team without refetching and is remembered', async () => {
  const view = await teamPage({ viewer: VISITOR, m: mon({ nickname: NICKNAME }) });
  const toggle = view.page.document.getElementById('team-customs');
  assert.equal(toggle.checked, true);

  toggle.checked = false;
  view.page.fire(toggle, 'change');
  assert.equal(nameOf(view), SPECIES);
  assert.equal(view.page.evaluate(`localStorage.getItem(${JSON.stringify(STORE_KEY)})`), 'off');

  toggle.checked = true;
  view.page.fire(toggle, 'change');
  assert.equal(nameOf(view), NICKNAME);
  assert.equal(view.page.evaluate(`localStorage.getItem(${JSON.stringify(STORE_KEY)})`), null);
});

test('visitors and signed-out viewers get no edit controls', async () => {
  for (const viewer of [VISITOR, null]) {
    const view = await teamPage({ viewer, m: mon({ customSprite: SPRITE }) });
    assert.equal(view.find('.tm-edit-nickname'), null);
    assert.equal(view.find('.tm-sprite-tools'), null);
  }
});

test('the owner and an admin get the controls, reset only once a sprite is set, none on a rerolled-out mon', async () => {
  const owner = await teamPage();
  assert.ok(owner.find('.tm-edit-nickname'));
  assert.ok(owner.find('.tm-sprite-upload'));
  assert.equal(owner.find('.tm-sprite-reset'), null);

  const admin = await teamPage({ viewer: VISITOR, admin: true, m: mon({ customSprite: SPRITE }) });
  assert.ok(admin.find('.tm-sprite-reset'));

  const replaced = await teamPage({ m: mon({ replaced: true }) });
  assert.equal(replaced.page.document.getElementById('team-body').querySelector('.tm-edit-nickname'), null);
});

test('editing the nickname saves it on Enter and shows what the server kept', async () => {
  const view = await teamPage({ reply: () => ({ json: { nickname: NICKNAME, spriteUrl: null } }) });

  view.page.fire(view.find('.tm-edit-nickname'), 'click');
  const input = view.find('.tm-nickname-input');
  assert.equal(input.maxLength, NICKNAME_MAX);
  assert.equal(input.value, '');
  input.value = `  ${NICKNAME}  `;
  view.page.fire(input, 'keydown', { key: 'Enter' });
  view.page.fire(input, 'blur');
  await settled();

  assert.deepEqual(view.sent.map((s) => [s.path, s.method]), [[`${PICKS}/nickname`, 'PUT']]);
  assert.deepEqual(JSON.parse(view.sent[0].body), { nickname: `  ${NICKNAME}  ` });
  assert.equal(nameOf(view), NICKNAME);
  assert.equal(view.find('.tm-species').querySelector('i').textContent, SPECIES);
});

test('Escape leaves the nickname unchanged and sends nothing', async () => {
  const view = await teamPage({ m: mon({ nickname: NICKNAME }), reply: () => assert.fail('nothing should be sent') });

  view.page.fire(view.find('.tm-edit-nickname'), 'click');
  const input = view.find('.tm-nickname-input');
  assert.equal(input.value, NICKNAME);
  input.value = 'other';
  view.page.fire(input, 'keydown', { key: 'Escape' });
  await settled();

  assert.equal(view.sent.length, 0);
  assert.equal(nameOf(view), NICKNAME);
});

test('a picked file is uploaded as the sprite and shown, keeping the nickname', async () => {
  const view = await teamPage({ m: mon({ nickname: NICKNAME }), reply: () => ({ json: { nickname: NICKNAME, spriteUrl: OTHER_SPRITE } }) });
  const picked = { name: 'sprite.png' };

  const file = view.find('.tm-sprite-tools').querySelector('input');
  assert.equal(file.type, 'file');
  assert.equal(file.accept, 'image/png,image/jpeg,image/webp');
  file.files = [picked];
  view.page.fire(file, 'change');
  await settled();

  assert.deepEqual(view.sent.map((s) => [s.path, s.method]), [[`${PICKS}/sprite`, 'PUT']]);
  assert.equal(view.sent[0].body, picked);
  assert.equal(view.find('.tm-sprite').src, OTHER_SPRITE);
  assert.ok(view.find('.tm-sprite-reset'));
  assert.equal(nameOf(view), NICKNAME);
});

test('resetting the sprite goes back to the stock one', async () => {
  const view = await teamPage({ m: mon({ customSprite: SPRITE }), reply: () => ({ json: { nickname: null, spriteUrl: null } }) });

  view.page.fire(view.find('.tm-sprite-reset'), 'click');
  await settled();

  assert.deepEqual(view.sent.map((s) => [s.path, s.method]), [[`${PICKS}/sprite`, 'DELETE']]);
  assert.notEqual(view.find('.tm-sprite').src, SPRITE);
  assert.equal(view.find('.tm-sprite-reset'), null);
});

test('a refused write shows the server\'s reason on the card', async () => {
  const reason = 'Only PNG, JPEG or WebP images.';
  const view = await teamPage({ reply: () => ({ status: FORBIDDEN, json: { error: reason } }) });

  const file = view.find('.tm-sprite-tools').querySelector('input');
  file.files = [{ name: 'x.svg' }];
  view.page.fire(file, 'change');
  await settled();

  assert.equal(view.find('.tm-custom-error').textContent, reason);
});

test('the toggle sits at the top of the team page', () => {
  const page = loadPage();
  const teamPage = page.document.getElementById('team-page');
  const first = teamPage.children[0];
  assert.ok(first.classList.contains('team-customs-toggle'));
  assert.equal(first.querySelector('input').id, 'team-customs');
});
