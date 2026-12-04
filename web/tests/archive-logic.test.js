'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { archiveFor } = require('../archive-logic.js');

const archives = { 'ZST 4': 'https://zst4.loomhozer.ca' };
const zst4 = { name: 'ZST 4', url: 'https://zst4.loomhozer.ca' };

test('the encoded fragment a browser keeps picks the archive', () => {
  assert.deepEqual(archiveFor('#ZST%204', archives), zst4);
});

test('a raw space, other case and stray spaces still match', () => {
  assert.deepEqual(archiveFor('#ZST 4', archives), zst4);
  assert.deepEqual(archiveFor('#zst%204', archives), zst4);
  assert.deepEqual(archiveFor('# ZST 4 ', archives), zst4);
});

test('no fragment, or one naming no archive, stays on the current site', () => {
  assert.equal(archiveFor('', archives), null);
  assert.equal(archiveFor('#', archives), null);
  assert.equal(archiveFor('#ZST 5', archives), null);
  assert.equal(archiveFor('#ZST', archives), null);
});

test('a malformed escape is matched as written instead of throwing', () => {
  assert.equal(archiveFor('#ZST%4', archives), null);
  assert.deepEqual(archiveFor('#100%', { '100%': 'http://x' }), { name: '100%', url: 'http://x' });
});

test('no archives configured means no archive', () => {
  assert.equal(archiveFor('#ZST 4', undefined), null);
  assert.equal(archiveFor('#ZST 4', {}), null);
});
