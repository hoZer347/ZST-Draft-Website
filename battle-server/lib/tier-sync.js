'use strict';

// Keeps data/tiers.json (the teambuilder's league tiers) in step with the league's
// Google Sheet, the single source of truth for tiers (the same sheet PokedexSync reads
// on the .NET side). The sheet carries EVERY pool row, including Z/X rows and the
// megas, whereas the .NET draft only imports draftable S/A/B/C.
//
// serve-client.js runs startTierSync, so a sheet edit reaches the teambuilder without
// anyone re-running a script: a hand-synced snapshot had fallen behind the sheet and
// left every newly tiered mega Illegal. scripts/sync-tiers.js is the one-off CLI.
//
// Keys are Showdown species ids (toID of the sheet's "Raw (Showdown)" column); values
// are the tier letter. Only S/A/B/C/X/Z rows are kept.

const { execFile } = require('child_process');
const fs = require('fs');
const path = require('path');

// Same sheet as server/appsettings.json (SheetCsvUrl).
const SHEET_CSV = 'https://docs.google.com/spreadsheets/d/1JTOAxHBwtHT5bkAUGbFAz9SIk2TTi_aBb5RhxDDYDZw/export?format=csv';
const ROOT = path.join(__dirname, '..');
const TIERS_FILE = path.join(ROOT, 'data', 'tiers.json');
const TABLES_FILE = path.join(ROOT, 'client', 'play.pokemonshowdown.com', 'data', 'teambuilder-tables.js');
const PATCH_SCRIPT = path.join(ROOT, 'scripts', 'patch-client-tiers.js');
const VALID = new Set(['S', 'A', 'B', 'C', 'X', 'Z']);
const TIER_COLUMN = 'Tier';
const SPECIES_COLUMN = 'Raw (Showdown)';
// The header patch-client-tiers.js gives the Banned group. Its presence in the tables
// file means the client is already patched; a client rebuild drops it.
const PATCHED_MARKER = '"Banned (X)"';
const SYNC_INTERVAL_MS = 30 * 60 * 1000;

const toID = (s) => ('' + (s || '')).toLowerCase().replace(/[^a-z0-9]/g, '');

// Minimal RFC-4180-ish CSV splitter (handles quoted fields with commas/newlines).
function parseCsv(text) {
  const rows = [];
  let row = [];
  let field = '';
  let inQ = false;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (inQ) {
      if (c === '"') { if (text[i + 1] === '"') { field += '"'; i++; } else inQ = false; }
      else field += c;
    } else if (c === '"') inQ = true;
    else if (c === ',') { row.push(field); field = ''; }
    else if (c === '\r') { /* skip */ }
    else if (c === '\n') { row.push(field); rows.push(row); row = []; field = ''; }
    else field += c;
  }
  if (field.length || row.length) { row.push(field); rows.push(row); }
  return rows;
}

// The sheet's CSV -> { tiers: { id: tier } sorted by id, counts: { tier: n } }.
// The last row wins on a duplicate id.
function tiersFromCsv(text) {
  const rows = parseCsv(text);
  if (!rows.length) throw new Error('empty sheet');
  const header = rows[0].map((h) => h.trim());
  const tierCol = header.indexOf(TIER_COLUMN);
  const speciesCol = header.indexOf(SPECIES_COLUMN);
  if (tierCol < 0 || speciesCol < 0) throw new Error(`missing ${TIER_COLUMN}/${SPECIES_COLUMN} columns; header: ${header.join('|')}`);

  const found = {};
  for (let i = 1; i < rows.length; i++) {
    const tier = (rows[i][tierCol] || '').trim().toUpperCase();
    const id = toID(rows[i][speciesCol]);
    if (!id || !VALID.has(tier)) continue;
    found[id] = tier;
  }
  const tiers = {};
  const counts = {};
  for (const id of Object.keys(found).sort()) {
    tiers[id] = found[id];
    counts[found[id]] = (counts[found[id]] || 0) + 1;
  }
  return { tiers, counts };
}

// One id per line, sorted, so the file diffs cleanly.
function formatTiers(tiers) {
  return JSON.stringify(tiers).replace(/","/g, '",\n"').replace(/^\{/, '{\n').replace(/\}$/, '\n}') + '\n';
}

function readOr(file, fallback) {
  try { return fs.readFileSync(file, 'utf8'); } catch { return fallback; }
}

// Fetch the sheet and rewrite the tiers file if it changed.
// Returns { changed, count, counts }.
async function syncTiers({ fetchImpl = fetch, file = TIERS_FILE } = {}) {
  const res = await fetchImpl(SHEET_CSV, { redirect: 'follow' });
  if (!res.ok) throw new Error(`sheet fetch HTTP ${res.status}`);
  const { tiers, counts } = tiersFromCsv(await res.text());
  const text = formatTiers(tiers);
  const changed = readOr(file, null) !== text;
  if (changed) {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, text);
  }
  return { changed, count: Object.keys(tiers).length, counts };
}

function tablesPatched(tablesFile = TABLES_FILE) {
  return readOr(tablesFile, '').includes(PATCHED_MARKER);
}

function runPatch(script = PATCH_SCRIPT) {
  return new Promise((resolve, reject) => {
    execFile(process.execPath, [script], { cwd: ROOT }, (err, stdout, stderr) => {
      if (err) reject(new Error(`${path.basename(script)} failed: ${stderr || err.message}`));
      else resolve(stdout);
    });
  });
}

// Sync now, then every intervalMs. Re-patches the client when the tiers changed or a
// client rebuild left the tables unpatched. A failed sync keeps the last good tiers.
// Returns { done: the first run's promise, stop() }.
function startTierSync({
  fetchImpl = fetch,
  file = TIERS_FILE,
  tablesFile = TABLES_FILE,
  patch = runPatch,
  intervalMs = SYNC_INTERVAL_MS,
  log = console.log,
} = {}) {
  let running = null;
  const once = async () => {
    try {
      const { changed, count, counts } = await syncTiers({ fetchImpl, file });
      if (changed) log(`[tiers] synced ${count} mons from the sheet ${JSON.stringify(counts)}`);
      if (changed || !tablesPatched(tablesFile)) {
        await patch();
        log('[tiers] patched the teambuilder tables');
      }
    } catch (e) {
      log(`[tiers] sync failed, keeping the last tiers: ${e.message}`);
    }
  };
  const tick = () => { if (!running) running = once().finally(() => { running = null; }); return running; };
  const done = tick();
  const timer = setInterval(tick, intervalMs);
  if (timer.unref) timer.unref();
  return { done, stop: () => clearInterval(timer) };
}

module.exports = { SHEET_CSV, TIERS_FILE, parseCsv, tiersFromCsv, formatTiers, syncTiers, tablesPatched, startTierSync };
