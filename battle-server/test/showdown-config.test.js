'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const { leanSubprocesses, LEAN_SUBPROCESSES } = require('../lib/showdown-config');

const STOCK = `exports.port = 8000;

exports.subprocesses = {
\t/**
\t * network - the number of networking child processes to spawn
\t */
\tnetwork: 1,
\tsimulator: 1,

\t/** for validating teams */
\tvalidator: 1,
\tdatasearch: 1,
};

exports.watchconfig = true;
`;
const LEGACY = STOCK + '\n// [draft-league] single worker: reliable on a loaded dev box\nexports.workers = 1;\n';

test('replaces the stock multi-line subprocesses block', () => {
  const out = leanSubprocesses(STOCK);
  assert.ok(out.includes(LEAN_SUBPROCESSES));
  assert.ok(!out.includes('networking child processes'));
  assert.ok(out.startsWith('exports.port = 8000;'));
  assert.ok(out.includes('exports.watchconfig = true;'));
});

test('drops the legacy workers line and its comment', () => {
  const out = leanSubprocesses(LEGACY);
  assert.ok(!/exports\.workers/.test(out));
  assert.ok(!out.includes('single worker'));
  assert.strictEqual(out.trimEnd(), leanSubprocesses(STOCK).trimEnd());
});

test('drops a workers line without the draft-league comment, keeping its neighbours', () => {
  const out = leanSubprocesses('exports.a = 1;\nexports.workers = 4;\nexports.b = 2;\n');
  assert.strictEqual(out, 'exports.a = 1;\nexports.b = 2;\n');
});

test('is idempotent on an already patched config', () => {
  const once = leanSubprocesses(LEGACY);
  assert.strictEqual(leanSubprocesses(once), once);
});

test('lists every Showdown process type', () => {
  const types = ['localartemis', 'remoteartemis', 'battlesearch', 'datasearch', 'friends',
    'chatdb', 'pm', 'modlog', 'network', 'simulator', 'validator', 'verifier'];
  for (const t of types) assert.match(LEAN_SUBPROCESSES, new RegExp(`\\b${t}: \\d`), t);
});
