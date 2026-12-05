'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { test } = require('node:test');

const { tiersFromCsv, formatTiers, syncTiers, startTierSync } = require('../lib/tier-sync');

const CSV = [
  'Name,Tier,"Raw (Showdown)",Notes',
  'Garchomp Mega Z,A,Garchomp-Mega-Z,"new, mega"',
  'Darkrai Mega,?,Darkrai-Mega,',
  'Golisopod Mega,s,Golisopod-Mega,',
  'Magearna Mega,X,Magearna-Mega,',
  'Blank,,,',
  'Zeraora Mega,A,Zeraora-Mega,',
].join('\r\n');

const sheet = (text, ok = true) => async () => ({ ok, status: ok ? 200 : 503, text: async () => text });

function tempDir() {
  return fs.mkdtempSync(path.join(os.tmpdir(), 'tier-sync-'));
}

test('tiersFromCsv keeps valid tiers by species id, sorted, and skips unknown tiers', () => {
  const { tiers, counts } = tiersFromCsv(CSV);
  assert.deepStrictEqual(tiers, { garchompmegaz: 'A', golisopodmega: 'S', magearnamega: 'X', zeraoramega: 'A' });
  assert.deepStrictEqual(Object.keys(tiers), ['garchompmegaz', 'golisopodmega', 'magearnamega', 'zeraoramega']);
  assert.deepStrictEqual(counts, { A: 2, S: 1, X: 1 });
});

test('tiersFromCsv rejects a sheet without the tier columns', () => {
  assert.throws(() => tiersFromCsv('Name,Tier\nGarchomp,A'), /missing Tier\/Raw \(Showdown\)/);
});

test('formatTiers writes one id per line and round-trips', () => {
  const tiers = { a: 'S', b: 'C' };
  const text = formatTiers(tiers);
  assert.strictEqual(text, '{\n"a":"S",\n"b":"C"\n}\n');
  assert.deepStrictEqual(JSON.parse(text), tiers);
});

test('syncTiers writes the file only when the sheet changed it', async () => {
  const file = path.join(tempDir(), 'data', 'tiers.json');
  const first = await syncTiers({ fetchImpl: sheet(CSV), file });
  assert.deepStrictEqual([first.changed, first.count], [true, 4]);
  assert.strictEqual(JSON.parse(fs.readFileSync(file, 'utf8')).golisopodmega, 'S');
  const again = await syncTiers({ fetchImpl: sheet(CSV), file });
  assert.strictEqual(again.changed, false);
});

test('syncTiers keeps the last tiers when the sheet fetch fails', async () => {
  const file = path.join(tempDir(), 'tiers.json');
  fs.writeFileSync(file, 'old');
  await assert.rejects(syncTiers({ fetchImpl: sheet('', false), file }), /HTTP 503/);
  assert.strictEqual(fs.readFileSync(file, 'utf8'), 'old');
});

test('startTierSync patches the client when the tiers change, and not when nothing changed', async () => {
  const dir = tempDir();
  const file = path.join(dir, 'tiers.json');
  const tablesFile = path.join(dir, 'teambuilder-tables.js');
  fs.writeFileSync(tablesFile, 'headers "Banned (X)"');
  let patches = 0;
  const opts = { fetchImpl: sheet(CSV), file, tablesFile, patch: async () => { patches++; }, log: () => {} };

  const first = startTierSync(opts);
  await first.done;
  first.stop();
  assert.strictEqual(patches, 1);

  const second = startTierSync(opts);
  await second.done;
  second.stop();
  assert.strictEqual(patches, 1);
});

test('startTierSync re-patches tables a client rebuild left unpatched', async () => {
  const dir = tempDir();
  const file = path.join(dir, 'tiers.json');
  const tablesFile = path.join(dir, 'teambuilder-tables.js');
  fs.writeFileSync(file, formatTiers(tiersFromCsv(CSV).tiers));
  fs.writeFileSync(tablesFile, 'freshly built, no league tiers');
  let patches = 0;
  const run = startTierSync({ fetchImpl: sheet(CSV), file, tablesFile, patch: async () => { patches++; }, log: () => {} });
  await run.done;
  run.stop();
  assert.strictEqual(patches, 1);
});

test('startTierSync logs a failed sync and does not patch', async () => {
  const dir = tempDir();
  const logs = [];
  let patches = 0;
  const run = startTierSync({
    fetchImpl: sheet('', false),
    file: path.join(dir, 'tiers.json'),
    tablesFile: path.join(dir, 'teambuilder-tables.js'),
    patch: async () => { patches++; },
    log: (m) => logs.push(m),
  });
  await run.done;
  run.stop();
  assert.strictEqual(patches, 0);
  assert.match(logs.join('\n'), /sync failed, keeping the last tiers/);
});
