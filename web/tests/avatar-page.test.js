'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const DEAD_AVATAR = 'https://cdn.discordapp.com/avatars/411017562558824459/oldhash.png';
const PLAYER = { discordId: '411017562558824459', username: 'penguinchump', avatarUrl: DEAD_AVATAR, isAdmin: false, source: 'discord', hasTeam: true };
const STANDING = { teamId: 1, trainer: 'penguinchump', avatarUrl: DEAD_AVATAR, wins: 1, losses: 0, draws: 0, koDiff: 2, totalKos: 4, totalFaints: 2, mvp: null };

const settled = () => new Promise((resolve) => setImmediate(resolve));

function brokenImage(page, img) {
  page.fire(img, 'error');
}

test('a player whose avatar fails to load shows the blank placeholder', async () => {
  const page = loadPage();
  page.evaluate('Auth').authFetch = async () => ({ ok: true, status: 200, json: async () => [PLAYER] });
  await page.evaluate('loadPlayers()');
  await settled();

  const img = page.document.querySelector('.player-avatar');
  assert.equal(img.src, DEAD_AVATAR);

  brokenImage(page, img);

  assert.ok(img.classList.contains('player-avatar--blank'));
});

test('a standings row whose avatar fails to load shows the blank slot', () => {
  const page = loadPage();
  const card = page.evaluate('standingsCard')([STANDING]);
  const slot = card.querySelector('.standings-avatar');

  brokenImage(page, slot.querySelector('img'));

  assert.ok(slot.classList.contains('standings-avatar--blank'));
  assert.equal(slot.querySelector('img'), null);
});
