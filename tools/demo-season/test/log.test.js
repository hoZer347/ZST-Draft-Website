'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');

const { LOG_FILE, LOG_FOLDER, captureConsoleErrors, createLog } = require('../lib/log');

test('console.error lands in run.log, so a detached run keeps why a decider died', (t) => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-log-'));
  const original = console.error;
  const write = process.stdout.write;
  t.after(() => {
    console.error = original;
    process.stdout.write = write;
    fs.rmSync(root, { recursive: true, force: true });
  });
  process.stdout.write = () => true;
  captureConsoleErrors(createLog(root));
  console.error('decide host died, respawning: %s', 'bad weights');
  const text = fs.readFileSync(path.join(root, LOG_FOLDER, LOG_FILE), 'utf8');
  assert.match(text, /decide host died, respawning: bad weights\n$/);
});
