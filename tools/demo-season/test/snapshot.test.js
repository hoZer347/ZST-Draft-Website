'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');

const { CopyCode, NeedsCompile, NewestUnfinished } = require('../snapshot');
const paths = require('../lib/paths');

const OBSERVED = 'observed.json';
const MANIFEST = 'manifest.json';
const HOST_SOURCES = ['Decide.cu', 'DraftDecide.cu'];
const PREBUILT = ['Decide.exe', 'DraftDecide.exe'];
const HOUR_MS = 3600000;

function copyAt(root, iteration, { finished = false, observed = true } = {}) {
  const dir = path.join(root, 'draftbot', String(iteration));
  fs.mkdirSync(dir, { recursive: true });
  if (observed) fs.writeFileSync(path.join(dir, OBSERVED), JSON.stringify({ Iteration: iteration, Chosen: { All: [1] } }));
  if (finished) fs.writeFileSync(path.join(dir, MANIFEST), '{}');
}

test('a copy waiting for its compile is finished even after training has moved on', (t) => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-snapshot-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  copyAt(root, 100);
  copyAt(root, 150);
  copyAt(root, 200, { finished: true });
  copyAt(root, 300, { observed: false });
  const found = NewestUnfinished({ DRAFTLEAGUE_DEMO_ROOT: root });
  assert.equal(found.Observed.Iteration, 150);
  assert.equal(found.Layout.Dir, path.join(root, 'draftbot', '150'));
});

test('nothing is resumed when every copy is finished or there are none', (t) => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-snapshot-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  assert.equal(NewestUnfinished({ DRAFTLEAGUE_DEMO_ROOT: root }), null);
  copyAt(root, 200, { finished: true });
  assert.equal(NewestUnfinished({ DRAFTLEAGUE_DEMO_ROOT: root }), null);
});

function writeFile(file, text = '') {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, text);
}

function fakeDraftBot(root) {
  const draftBot = path.join(root, 'DraftBot');
  for (const source of HOST_SOURCES) writeFile(path.join(draftBot, 'Sim', 'Host', source));
  writeFile(path.join(draftBot, 'Sim', 'Host', 'DecideInput.h'));
  for (const exe of PREBUILT) writeFile(path.join(draftBot, 'Sim', 'Bin', exe), 'stale');
  writeFile(path.join(draftBot, 'Sim', 'Dex', 'Dex.json'), '{}');
  for (const folder of ['Showdown', 'Serve', 'League', 'Tools']) writeFile(path.join(draftBot, folder, 'A.js'));
  writeFile(path.join(draftBot, 'Showdown', 'node_modules', 'ws', 'index.js'));
  writeFile(path.join(draftBot, 'Config.json'), JSON.stringify({ Format: 'f' }));
  return draftBot;
}

test('a snapshot copies the decide host sources, never the prebuilt DraftBot exes', (t) => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-snapshot-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const staging = path.join(root, 'staging');
  CopyCode(fakeDraftBot(root), staging);
  for (const source of HOST_SOURCES)
    assert.ok(fs.existsSync(path.join(staging, 'src', 'Sim', 'Host', source)), `${source} not copied`);
  for (const exe of PREBUILT)
    assert.ok(!fs.existsSync(path.join(staging, 'Bin', exe)), `${exe} copied prebuilt`);
});

test('a snapshot needs a compile until every host is built from its own sources', (t) => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-snapshot-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const layout = paths.SnapshotLayout(root);
  writeFile(layout.BuildHostExe);
  assert.equal(NeedsCompile(layout), true);
  writeFile(layout.DecideExe);
  assert.equal(NeedsCompile(layout), true);
  writeFile(layout.DraftDecideExe);
  assert.equal(NeedsCompile(layout), false);
  const old = new Date(fs.statSync(path.join(__dirname, '..', 'BuildHost.cmd')).mtimeMs - HOUR_MS);
  fs.utimesSync(layout.DecideExe, old, old);
  assert.equal(NeedsCompile(layout), true);
});
