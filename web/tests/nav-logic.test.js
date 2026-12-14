'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { navFromUrl, navUrl, sameNav, archiveFor, teamToOpenAs } = require('../nav-logic.js');

const ORIGIN = 'https://zst.loomhozer.ca';
const at = (search, hash = '') => `${ORIGIN}/${search}${hash}`;
const nav = (fields) => ({ view: null, season: null, team: null, series: null, ...fields });

test('a bare address names no view, no season, no team and no series', () => {
  assert.deepEqual(navFromUrl(at('')), nav({}));
});

test('the season is the fragment, by name', () => {
  assert.equal(navFromUrl(at('?tab=stats', '#ZST 3')).season, 'ZST 3');
});

test('an encoded space and a raw one read the same, trimmed', () => {
  assert.equal(navFromUrl(at('', '#ZST%203')).season, 'ZST 3');
  assert.equal(navFromUrl(at('', '# ZST 3 ')).season, 'ZST 3');
});

test('an empty fragment names no season', () => {
  assert.equal(navFromUrl(at('', '#')).season, null);
  assert.equal(navFromUrl(at('', '#%20')).season, null);
});

test('a malformed escape reads as written instead of throwing', () => {
  assert.equal(navFromUrl(at('', '#100%')).season, '100%');
});

test('every field reads back from the address it writes', () => {
  const shown = nav({ view: 'teams', season: 'ZST 4', team: '123456789', series: '2:1' });

  assert.deepEqual(navFromUrl(`${ORIGIN}${navUrl(shown, at(''))}`), shown);
});

test('the season is written as the fragment and no season leaves none', () => {
  assert.equal(navUrl(nav({ view: 'stats', season: 'ZST 3' }), at('')), '/?tab=stats#ZST%203');
  assert.equal(navUrl(nav({ view: 'stats' }), at('', '#ZST 3')), '/?tab=stats');
});

test('empty fields and the retired ?season= parameter stay out of the address', () => {
  assert.equal(navUrl(nav({ view: 'stats' }), at('?season=20&team=1&series=1:0')), '/?tab=stats');
});

test('other parameters are kept', () => {
  assert.equal(navUrl(nav({ view: 'draft' }), at('?invite=abc')), '/?invite=abc&tab=draft');
});

test('a team id is escaped in the address and read back whole', () => {
  const shown = nav({ view: 'teams', team: 'dummy 1&x' });

  assert.equal(navFromUrl(`${ORIGIN}${navUrl(shown, at(''))}`).team, 'dummy 1&x');
});

test('malformed fields read as absent', () => {
  assert.deepEqual(navFromUrl(at('?tab=<script>&series=final&team=')), nav({}));
});

test('views are the same only when every field matches', () => {
  const a = nav({ view: 'teams', team: '1' });

  assert.ok(sameNav(a, { ...a }));
  assert.ok(sameNav(nav({ view: 'stats' }), { view: 'stats' }));
  assert.ok(!sameNav(a, { ...a, team: '2' }));
  assert.ok(!sameNav(a, { ...a, season: 'ZST 3' }));
  assert.ok(!sameNav(a, null));
  assert.ok(!sameNav(undefined, a));
});

const archives = { 'ZST 4 Archive': 'https://zst4.loomhozer.ca' };
const zst4 = { name: 'ZST 4 Archive', url: 'https://zst4.loomhozer.ca' };

test('the encoded fragment a browser keeps picks the archive', () => {
  assert.deepEqual(archiveFor('#ZST%204%20Archive', archives), zst4);
});

test('a raw space, other case and stray spaces still match an archive', () => {
  assert.deepEqual(archiveFor('#ZST 4 Archive', archives), zst4);
  assert.deepEqual(archiveFor('#zst%204%20archive', archives), zst4);
  assert.deepEqual(archiveFor('# ZST 4 Archive ', archives), zst4);
});

test('a season name is not an archive', () => {
  assert.equal(archiveFor('', archives), null);
  assert.equal(archiveFor('#', archives), null);
  assert.equal(archiveFor('#ZST 4', archives), null);
  assert.equal(archiveFor('#ZST 5', archives), null);
});

test('a malformed escape is matched as written instead of throwing', () => {
  assert.equal(archiveFor('#ZST%4', archives), null);
  assert.deepEqual(archiveFor('#100%', { '100%': 'http://x' }), { name: '100%', url: 'http://x' });
});

test('no archives configured means no archive', () => {
  assert.equal(archiveFor('#ZST 4 Archive', undefined), null);
  assert.equal(archiveFor('#ZST 4 Archive', {}), null);
});

const COACH = '100000000000000001';

test('signing in as a coach from a bare link opens their team', () => {
  assert.equal(teamToOpenAs(at(`?as=${COACH}`)), COACH);
  assert.equal(teamToOpenAs(at(`?as=${COACH}`, '#ZST 5')), COACH);
});

test('signing in as a coach from a link naming a tab stays on that tab', () => {
  assert.equal(teamToOpenAs(at(`?as=${COACH}&tab=draft`)), null);
  assert.equal(teamToOpenAs(at(`?as=${COACH}&tab=schedule`, '#ZST 5')), null);
});

test('signing in as a coach from a link naming a team leaves that team to the link', () => {
  assert.equal(teamToOpenAs(at(`?as=${COACH}&team=c2`)), null);
});

test('a malformed tab counts as absent, and no coach opens no team', () => {
  assert.equal(teamToOpenAs(at(`?as=${COACH}&tab=Draft!`)), COACH);
  assert.equal(teamToOpenAs(at('?tab=draft')), null);
  assert.equal(teamToOpenAs(at('')), null);
});
