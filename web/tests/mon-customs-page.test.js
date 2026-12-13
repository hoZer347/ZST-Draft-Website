'use strict';
const fs = require('node:fs');
const path = require('node:path');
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

const PIXELATED = 'pixelated';
const SMOOTH = 'auto';
const CSS = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8')
  .replace(/\/\*[\s\S]*?\*\//g, '')
  .replace(/@media[^{]*\{(?:[^{}]*\{[^}]*\})*\s*\}/g, '');

const settled = () => new Promise((resolve) => setImmediate(resolve));

const matches = (el, selector) => {
  try { return el.matches(selector); } catch { return false; }
};

// The image-rendering the top-level rules give `img`, later matching rules winning.
function imageRendering(img) {
  let value = SMOOTH;
  for (const [, selectors, body] of CSS.matchAll(/([^{}]+)\{([^}]*)\}/g)) {
    const declared = /(?:^|;)\s*image-rendering\s*:\s*([^;]+)/.exec(body);
    if (declared && selectors.split(',').some((s) => matches(img, s.trim()))) value = declared[1].trim();
  }
  return value;
}

const mon = (extra) => ({
  pickId: PICK, name: SPECIES, tier: 'B', type1: 'Electric', type2: null,
  ability1: 'Static', ability2: null, hiddenAbility: 'Lightning Rod',
  hp: 60, atk: 90, def: 55, spAtk: 90, spDef: 80, speed: 110,
  nickname: null, customSprite: null, stats: null,
  ...extra,
});

// The owner's team page as `viewer` sees it, with one mon. `reply` answers pick writes.
async function teamPage({ viewer = OWNER, admin = false, m = mon(), customsOff = false, reply, globals } = {}) {
  const page = loadPage({ globals });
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
    const team = /\/players\/([^/]+)\/team$/.exec(url.pathname);
    if (team)
      return { ok: true, status: 200, json: async () => ({ discordId: decodeURIComponent(team[1]), username: OWNER, banner: null, mons: [m] }) };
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

test('a nickname replaces the species name, which sits on the row under it in brackets and italics', async () => {
  const view = await teamPage({ viewer: VISITOR, m: mon({ nickname: NICKNAME }) });

  assert.equal(nameOf(view), NICKNAME);
  const species = view.find('.tm-species');
  assert.equal(species.textContent, `(${SPECIES})`);
  assert.equal(species.querySelector('i').textContent, SPECIES);
  assert.equal(view.find('.tm-name').querySelector('.tm-species'), null);
  const top = view.find('.tm-top');
  assert.equal(top.children[top.children.indexOf(view.find('.tm-name')) + 1], species);
});

test('for the owner the edit button stays on the name row, the species under it', async () => {
  const view = await teamPage({ m: mon({ nickname: NICKNAME }) });
  const name = view.find('.tm-name');
  assert.equal(name.children[name.children.indexOf(view.find('.tm-name-text')) + 1], view.find('.tm-edit-nickname'));
  assert.equal(name.querySelector('.tm-species'), null);
  assert.ok(view.find('.tm-top').querySelector('.tm-species'));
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

// Stock sprites are pixel art scaled nearest-neighbour, so no edge pixel is ever blended;
// an uploaded portrait is a full-resolution picture that must be resampled smoothly.
test('a custom sprite is drawn smooth while the stock sprite stays pixelated', async () => {
  const stock = await teamPage({ viewer: VISITOR });
  const custom = await teamPage({ viewer: VISITOR, m: mon({ customSprite: SPRITE }) });

  assert.equal(imageRendering(stock.find('.tm-sprite')), PIXELATED);
  assert.equal(imageRendering(custom.find('.tm-sprite')), SMOOTH);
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

test('the owner and an admin get the controls, reset only once a sprite is set, including on a rerolled-out mon', async () => {
  const owner = await teamPage();
  assert.ok(owner.find('.tm-edit-nickname'));
  assert.ok(owner.find('.tm-sprite-upload'));
  assert.equal(owner.find('.tm-sprite-reset'), null);

  const admin = await teamPage({ viewer: VISITOR, admin: true, m: mon({ customSprite: SPRITE }) });
  assert.ok(admin.find('.tm-sprite-reset'));

  const replaced = await teamPage({ m: mon({ replaced: true }) });
  assert.ok(replaced.card().classList.contains('tm-card--replaced'));
  assert.ok(replaced.find('.tm-edit-nickname'));
  assert.ok(replaced.find('.tm-sprite-upload'));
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

test('the Show Customizations toggle sits under the coach name in the team banner', () => {
  const page = loadPage();
  const banner = page.document.getElementById('team-banner');
  const toggle = page.document.getElementById('team-customs-toggle');
  page.evaluate(`renderTeamBanner(document.getElementById('team-banner'), { discordId: '1', username: 'Coach', banner: { title: 'Custom', imageUrl: null } }, { canEdit: false, season: null, footer: document.getElementById('team-customs-toggle') })`);
  const text = banner.querySelector('.team-banner-text');
  const rows = [...text.children];
  assert.equal(rows.at(-1), toggle);
  assert.ok(rows.indexOf(text.querySelector('.team-banner-coach')) < rows.indexOf(toggle));
  assert.ok(toggle.classList.contains('team-customs-toggle'));
  assert.equal(toggle.textContent.trim(), 'Show Customizations');
});

const OTHER_COACH = 'other-coach-id';

function sharedStorage() {
  const items = new Map();
  return {
    getItem: (key) => items.get(key) ?? null,
    setItem: (key, value) => { items.set(key, String(value)); },
    removeItem: (key) => { items.delete(key); },
  };
}

test('turning customizations off holds for every team opened after', async () => {
  const view = await teamPage({ viewer: VISITOR, m: mon({ nickname: NICKNAME }) });
  const toggle = view.page.document.getElementById('team-customs');
  toggle.checked = false;
  view.page.fire(toggle, 'change');

  await view.page.evaluate(`openTeam(${JSON.stringify(OTHER_COACH)})`);
  await settled();

  assert.equal(view.page.evaluate('teamPageId'), OTHER_COACH);
  assert.equal(view.page.document.getElementById('team-customs'), toggle);
  assert.equal(toggle.checked, false);
  assert.equal(nameOf(view), SPECIES);
});

test('the choice outlives signing out and starts the next sign-in the same way', async () => {
  const localStorage = sharedStorage();
  const first = await teamPage({ viewer: VISITOR, m: mon({ nickname: NICKNAME }), globals: { localStorage } });
  const toggle = first.page.document.getElementById('team-customs');
  toggle.checked = false;
  first.page.fire(toggle, 'change');
  await first.page.evaluate('Auth.logout()');

  const next = loadPage({ globals: { localStorage } });
  assert.equal(next.document.getElementById('team-customs').checked, false);
  const after = await teamPage({ viewer: OWNER, m: mon({ nickname: NICKNAME }), globals: { localStorage } });
  assert.equal(after.page.document.getElementById('team-customs').checked, false);
  assert.equal(nameOf(after), SPECIES);
});
