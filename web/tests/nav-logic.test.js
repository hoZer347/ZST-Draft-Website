'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { navFromUrl, navUrl, sameNav } = require('../nav-logic.js');

const ORIGIN = 'https://zst.loomhozer.ca';
const at = (search, hash = '') => `${ORIGIN}/${search}${hash}`;
const nav = (fields) => ({ view: null, season: 'current', team: null, series: null, ...fields });

test('a bare address names no view, the current season, no team and no series', () => {
  assert.deepEqual(navFromUrl(at('')), nav({}));
});

test('every field reads back from the address it writes', () => {
  const shown = nav({ view: 'teams', season: '20', team: '123456789', series: '2:1' });

  assert.deepEqual(navFromUrl(`${ORIGIN}${navUrl(shown, at(''))}`), shown);
});

test('the current season and empty fields stay out of the address', () => {
  assert.equal(navUrl(nav({ view: 'stats' }), at('?season=20&team=1&series=1:0')), '/?tab=stats');
});

test('other parameters and the fragment are kept', () => {
  assert.equal(navUrl(nav({ view: 'draft' }), at('?invite=abc', '#ZST%204')), '/?invite=abc&tab=draft#ZST%204');
});

test('a team id is escaped in the address and read back whole', () => {
  const shown = nav({ view: 'teams', team: 'dummy 1&x' });

  assert.equal(navFromUrl(`${ORIGIN}${navUrl(shown, at(''))}`).team, 'dummy 1&x');
});

test('malformed fields read as absent', () => {
  assert.deepEqual(navFromUrl(at('?tab=<script>&season=../x&series=final&team=')), nav({}));
});

test('views are the same only when every field matches', () => {
  const a = nav({ view: 'teams', team: '1' });

  assert.ok(sameNav(a, { ...a }));
  assert.ok(sameNav(nav({ view: 'stats' }), { view: 'stats', season: 'current' }));
  assert.ok(!sameNav(a, { ...a, team: '2' }));
  assert.ok(!sameNav(a, { ...a, season: '20' }));
  assert.ok(!sameNav(a, null));
  assert.ok(!sameNav(undefined, a));
});
