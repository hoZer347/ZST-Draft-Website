'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { engineDir } = require('../lib/engine');

const PATCH = path.join(__dirname, '..', 'patches', 'showdown-battle-perf.patch');
const TARGET = 'sim/battle.ts';

function git(cwd, args) {
  return execFileSync('git', ['-C', cwd, ...args], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
}

test('the battle perf patch applies to the engine checkout it is deployed onto', (t) => {
  const engine = engineDir({ requireChampions: true });
  let upstream;
  try { upstream = git(engine, ['show', `HEAD:${TARGET}`]); }
  catch { t.skip(`${engine} is not a git checkout`); return; }
  const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'perf-patch-'));
  try {
    git(scratch, ['init', '-q']);
    git(scratch, ['config', 'core.autocrlf', 'false']);
    fs.mkdirSync(path.join(scratch, path.dirname(TARGET)), { recursive: true });
    fs.writeFileSync(path.join(scratch, TARGET), upstream);
    assert.doesNotThrow(() => git(scratch, ['apply', '--check', PATCH]));
  } finally {
    fs.rmSync(scratch, { recursive: true, force: true });
  }
});
