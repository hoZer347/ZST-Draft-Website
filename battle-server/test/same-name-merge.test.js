'use strict';

// A coach signs in by name only (an unregistered user), and every tab they open logs
// in as that same name. lib/engine.js patches the engine's users.js so those logins
// merge into one session instead of the second tab getting |nametaken|.

const { test } = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const path = require('path');
const { engineDir, allowSameNameMerge } = require('../lib/engine');

const STOCK = 'if (!registered && !conflictUser.registered && conflictUser.latestIp === this.latestIp && !conflictUser.connected) {';

test('drops the disconnected and same-IP conditions for unregistered names', () => {
  const patched = allowSameNameMerge(STOCK);
  assert.ok(patched.startsWith('if (!registered && !conflictUser.registered /*'));
  assert.ok(!patched.includes('latestIp'));
  assert.ok(!patched.includes('connected)'));
});

test('is idempotent', () => {
  const once = allowSameNameMerge(STOCK);
  assert.strictEqual(allowSameNameMerge(once), once);
});

test('returns null when the check is not recognised', () => {
  assert.strictEqual(allowSameNameMerge('if (canMerge) {'), null);
});

test('recognises the engine the battle server runs', () => {
  const src = fs.readFileSync(path.join(engineDir(), 'dist', 'server', 'users.js'), 'utf8');
  assert.notStrictEqual(allowSameNameMerge(src), null);
});
