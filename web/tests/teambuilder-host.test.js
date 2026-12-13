'use strict';
const { test, afterEach } = require('node:test');
const assert = require('node:assert/strict');

const MODULE = require.resolve('../teambuilder.js');
const PUBLIC_HOST = 'https://play.loomhozer.ca';
const INSTANCE_HOST = 'http://127.0.0.1:8831';

function freshLoad() {
  delete require.cache[MODULE];
  return require(MODULE);
}

afterEach(() => {
  delete globalThis.DRAFT_CONFIG;
  delete require.cache[MODULE];
});

test('an instance with its own client points the Teambuilder there', () => {
  globalThis.DRAFT_CONFIG = { apiBase: '', teambuilderHost: INSTANCE_HOST };
  const { TEAMBUILDER_BASE, buildTeambuilderUrl } = freshLoad();
  assert.ok(TEAMBUILDER_BASE.startsWith(`${INSTANCE_HOST}/`));
  assert.ok(buildTeambuilderUrl('Coach', null).startsWith(INSTANCE_HOST));
});

test('without runtime config the public host stays', () => {
  globalThis.DRAFT_CONFIG = { apiBase: '' };
  const { TEAMBUILDER_BASE } = freshLoad();
  assert.ok(TEAMBUILDER_BASE.startsWith(`${PUBLIC_HOST}/`));
});

test('an empty teambuilderHost falls back to the host split', () => {
  globalThis.DRAFT_CONFIG = { teambuilderHost: '' };
  const { TEAMBUILDER_BASE } = freshLoad();
  assert.ok(TEAMBUILDER_BASE.startsWith(`${PUBLIC_HOST}/`));
});
