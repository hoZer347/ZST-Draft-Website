'use strict';

const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { test } = require('node:test');

const { TIERS_PATH, BANS_PATH, readTiers, formatTiers, syncTiers, syncBans, startTierSync } = require('../lib/tier-sync');

const API = 'http://site.test';
const SITE = { zeraoramega: 'A', golisopodmega: 'S', magearnamega: 'X', garchompmegaz: 'A', rattata: 'Z' };
const BANS = { banned: { moves: ['swagger'], items: ['brightpowder'] }, unbanned: { moves: [], items: ['firegem'] } };

const site = (body, ok = true) => {
  const calls = [];
  const fetchImpl = async (url) => {
    calls.push(url);
    return { ok, status: ok ? 200 : 503, json: async () => body };
  };
  return Object.assign(fetchImpl, { calls });
};

function tempDir() {
  return fs.mkdtempSync(path.join(os.tmpdir(), 'tier-sync-'));
}

function tempFiles(patched = true) {
  const dir = tempDir();
  const tablesFile = path.join(dir, 'teambuilder-tables.js');
  fs.writeFileSync(tablesFile, patched ? 'headers "Banned (X)"' : 'freshly built, no league tiers');
  return { file: path.join(dir, 'tiers.json'), bansFile: path.join(dir, 'bans.json'), tablesFile };
}

test('readTiers sorts the site\'s tiers by id and counts them', () => {
  const { tiers, counts } = readTiers(SITE);
  assert.deepStrictEqual(Object.keys(tiers), ['garchompmegaz', 'golisopodmega', 'magearnamega', 'rattata', 'zeraoramega']);
  assert.deepStrictEqual(counts, { A: 2, S: 1, X: 1, Z: 1 });
});

test('readTiers refuses an empty, malformed or unknown-tier answer', () => {
  assert.throws(() => readTiers({}), /no tiers/);
  assert.throws(() => readTiers(null), /not an object/);
  assert.throws(() => readTiers([['gengar', 'A']]), /not an object/);
  assert.throws(() => readTiers({ gengar: 'Untiered' }), /unknown tier "Untiered" for gengar/);
});

test('formatTiers writes one id per line and round-trips', () => {
  const tiers = { a: 'S', b: 'C' };
  const text = formatTiers(tiers);
  assert.strictEqual(text, '{\n"a":"S",\n"b":"C"\n}\n');
  assert.deepStrictEqual(JSON.parse(text), tiers);
});

test('syncTiers reads the site\'s tiers endpoint and writes the file only when it changed', async () => {
  const file = path.join(tempDir(), 'data', 'tiers.json');
  const fetchImpl = site(SITE);
  const first = await syncTiers({ apiBase: API, fetchImpl, file });
  assert.deepStrictEqual(fetchImpl.calls, [`${API}${TIERS_PATH}`]);
  assert.deepStrictEqual([first.changed, first.count], [true, 5]);
  assert.strictEqual(JSON.parse(fs.readFileSync(file, 'utf8')).golisopodmega, 'S');
  const again = await syncTiers({ apiBase: API, fetchImpl, file });
  assert.strictEqual(again.changed, false);
});

test('syncTiers keeps the last tiers when the site fails or has none', async () => {
  const file = path.join(tempDir(), 'tiers.json');
  fs.writeFileSync(file, 'old');
  await assert.rejects(syncTiers({ apiBase: API, fetchImpl: site(SITE, false), file }), /HTTP 503/);
  await assert.rejects(syncTiers({ apiBase: API, fetchImpl: site({}), file }), /no tiers/);
  assert.strictEqual(fs.readFileSync(file, 'utf8'), 'old');
});

test('startTierSync patches the client when the tiers change, and not when nothing changed', async () => {
  const { file, bansFile, tablesFile } = tempFiles();
  let patches = 0;
  const opts = { apiBase: API, fetchImpl: site(SITE), file, bansFile, tablesFile, patch: async () => { patches++; }, log: () => {} };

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
  const { file, bansFile, tablesFile } = tempFiles(false);
  fs.writeFileSync(file, formatTiers(readTiers(SITE).tiers));
  let patches = 0;
  const run = startTierSync({ apiBase: API, fetchImpl: site(SITE), file, bansFile, tablesFile, patch: async () => { patches++; }, log: () => {} });
  await run.done;
  run.stop();
  assert.strictEqual(patches, 1);
});

test('startTierSync logs a failed sync and does not patch', async () => {
  const { file, bansFile, tablesFile } = tempFiles(false);
  const logs = [];
  let patches = 0;
  const run = startTierSync({
    apiBase: API,
    fetchImpl: site(SITE, false),
    file,
    bansFile,
    tablesFile,
    patch: async () => { patches++; },
    log: (m) => logs.push(m),
  });
  await run.done;
  run.stop();
  assert.strictEqual(patches, 0);
  assert.match(logs.join('\n'), /sync failed, keeping the last tiers/);
});

test('refresh picks up an edit made on the site at once', async () => {
  const { file, bansFile, tablesFile } = tempFiles();
  const body = { ...SITE };
  let patches = 0;
  const run = startTierSync({ apiBase: API, fetchImpl: site(body), file, bansFile, tablesFile, patch: async () => { patches++; }, log: () => {} });
  await run.done;

  body.rattata = 'C';
  await run.refresh();
  run.stop();
  assert.strictEqual(JSON.parse(fs.readFileSync(file, 'utf8')).rattata, 'C');
  assert.strictEqual(patches, 2);
});

test('a refresh during a sync runs one more sync after it, so a mid-sync edit is not lost', async () => {
  const { file, bansFile, tablesFile } = tempFiles();
  const body = { ...SITE };
  let release;
  const gate = new Promise((resolve) => { release = resolve; });
  let fetches = 0;
  const fetchImpl = async (url) => {
    if (url.endsWith(BANS_PATH)) return { ok: true, status: 200, json: async () => BANS };
    fetches++;
    const snapshot = { ...body };
    if (fetches === 1) await gate;
    return { ok: true, status: 200, json: async () => snapshot };
  };
  const run = startTierSync({ apiBase: API, fetchImpl, file, bansFile, tablesFile, patch: async () => {}, log: () => {} });

  body.rattata = 'C';
  run.refresh();
  run.refresh();
  release();
  await run.done;
  run.stop();
  assert.strictEqual(fetches, 2);
  assert.strictEqual(JSON.parse(fs.readFileSync(file, 'utf8')).rattata, 'C');
});

const bySite = (routes) => {
  const calls = [];
  const fetchImpl = async (url) => {
    calls.push(url);
    const body = routes[url.slice(API.length)];
    return { ok: body !== undefined, status: body !== undefined ? 200 : 503, json: async () => body };
  };
  return Object.assign(fetchImpl, { calls });
};

test('syncBans reads the site\'s bans endpoint and writes the file only when it changed', async () => {
  const file = path.join(tempDir(), 'data', 'bans.json');
  const fetchImpl = site(BANS);
  assert.strictEqual((await syncBans({ apiBase: API, fetchImpl, file })).changed, true);
  assert.deepStrictEqual(fetchImpl.calls, [`${API}${BANS_PATH}`]);
  assert.deepStrictEqual(JSON.parse(fs.readFileSync(file, 'utf8')), BANS);
  assert.strictEqual((await syncBans({ apiBase: API, fetchImpl, file })).changed, false);
});

test('syncBans keeps the last bans when the site fails or answers without every list', async () => {
  const file = path.join(tempDir(), 'bans.json');
  fs.writeFileSync(file, 'old');
  await assert.rejects(syncBans({ apiBase: API, fetchImpl: site(BANS, false), file }), /HTTP 503/);
  await assert.rejects(syncBans({ apiBase: API, fetchImpl: site({ banned: BANS.banned }), file }), /unbanned\.moves/);
  await assert.rejects(syncBans({ apiBase: API, fetchImpl: site(null), file }), /banned\.moves/);
  assert.strictEqual(fs.readFileSync(file, 'utf8'), 'old');
});

test('startTierSync syncs the bans with the tiers, and refresh picks up a ban edit at once', async () => {
  const { file, bansFile, tablesFile } = tempFiles();
  const bans = JSON.parse(JSON.stringify(BANS));
  const logs = [];
  const run = startTierSync({
    apiBase: API,
    fetchImpl: bySite({ [TIERS_PATH]: SITE, [BANS_PATH]: bans }),
    file,
    bansFile,
    tablesFile,
    patch: async () => {},
    log: (m) => logs.push(m),
  });
  await run.done;
  assert.deepStrictEqual(JSON.parse(fs.readFileSync(bansFile, 'utf8')), BANS);

  bans.banned.moves.push('thunderbolt');
  await run.refresh();
  run.stop();
  assert.deepStrictEqual(JSON.parse(fs.readFileSync(bansFile, 'utf8')).banned.moves, ['swagger', 'thunderbolt']);
  assert.match(logs.join('\n'), /\[bans\] synced/);
});

test('a failed bans sync keeps the last bans and still syncs the tiers', async () => {
  const { file, bansFile, tablesFile } = tempFiles();
  fs.writeFileSync(bansFile, 'old');
  const logs = [];
  const run = startTierSync({
    apiBase: API,
    fetchImpl: bySite({ [TIERS_PATH]: SITE }),
    file,
    bansFile,
    tablesFile,
    patch: async () => {},
    log: (m) => logs.push(m),
  });
  await run.done;
  run.stop();
  assert.strictEqual(fs.readFileSync(bansFile, 'utf8'), 'old');
  assert.strictEqual(JSON.parse(fs.readFileSync(file, 'utf8')).rattata, 'Z');
  assert.match(logs.join('\n'), /\[bans\] sync failed, keeping the last bans/);
});
