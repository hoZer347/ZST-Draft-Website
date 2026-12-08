'use strict';

// Keeps data/tiers.json (the teambuilder's league tiers) in step with the site, the
// single source of truth for tiers: GET /api/showdown/tiers serves the current season's
// pokédex as { species id: tier letter }, sorted, untiered mons left out.
//
// serve-client.js runs startTierSync on start and every 30 minutes, and the site pings
// POST /tiers/refresh after an admin edit or a sheet sync so a change shows at once.
// A client rebuild drops the patched tables, so a tick also re-patches when they lack
// the league's tier headers.

const { execFile } = require('child_process');
const fs = require('fs');
const path = require('path');

const ROOT = path.join(__dirname, '..');
const TIERS_FILE = path.join(ROOT, 'data', 'tiers.json');
const TABLES_FILE = path.join(ROOT, 'client', 'play.pokemonshowdown.com', 'data', 'teambuilder-tables.js');
const PATCH_SCRIPT = path.join(ROOT, 'scripts', 'patch-client-tiers.js');
const BANS_FILE = path.join(ROOT, 'data', 'bans.json');
const TIERS_PATH = '/api/showdown/tiers';
const BANS_PATH = '/api/showdown/bans';
const VALID = new Set(['S', 'A', 'B', 'C', 'X', 'Z']);
// The header patch-client-tiers.js gives the Banned group; a client rebuild drops it.
const PATCHED_MARKER = '"Banned (X)"';
const SYNC_INTERVAL_MS = 30 * 60 * 1000;

// The site's { id: tier } -> { tiers sorted by id, counts: { tier: n } }. An empty or
// malformed answer throws, so a site with no season never blanks the teambuilder.
function readTiers(body) {
  if (!body || typeof body !== 'object' || Array.isArray(body)) throw new Error('tiers are not an object');
  const tiers = {};
  const counts = {};
  for (const id of Object.keys(body).sort()) {
    const tier = body[id];
    if (!VALID.has(tier)) throw new Error(`unknown tier ${JSON.stringify(tier)} for ${id}`);
    tiers[id] = tier;
    counts[tier] = (counts[tier] || 0) + 1;
  }
  if (!Object.keys(tiers).length) throw new Error('the site has no tiers');
  return { tiers, counts };
}

// One id per line, sorted, so the file diffs cleanly.
function formatTiers(tiers) {
  return JSON.stringify(tiers).replace(/","/g, '",\n"').replace(/^\{/, '{\n').replace(/\}$/, '\n}') + '\n';
}

function readOr(file, fallback) {
  try { return fs.readFileSync(file, 'utf8'); } catch { return fallback; }
}

// Fetch the site's tiers and rewrite the tiers file if they changed.
// Returns { changed, count, counts }.
async function syncTiers({ apiBase, fetchImpl = fetch, file = TIERS_FILE }) {
  const res = await fetchImpl(`${apiBase}${TIERS_PATH}`);
  if (!res.ok) throw new Error(`tiers fetch HTTP ${res.status}`);
  const { tiers, counts } = readTiers(await res.json());
  const text = formatTiers(tiers);
  const changed = readOr(file, null) !== text;
  if (changed) {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, text);
  }
  return { changed, count: Object.keys(tiers).length, counts };
}

// Fetch the site's move and item bans and rewrite the bans file if they changed.
// A malformed answer throws, so the previous file is kept.
async function syncBans({ apiBase, fetchImpl = fetch, file = BANS_FILE }) {
  const res = await fetchImpl(`${apiBase}${BANS_PATH}`);
  if (!res.ok) throw new Error(`bans fetch HTTP ${res.status}`);
  const body = await res.json();
  for (const group of ['banned', 'unbanned']) {
    for (const list of ['moves', 'items']) {
      if (!body || !body[group] || !Array.isArray(body[group][list])) throw new Error(`bans lack ${group}.${list}`);
    }
  }
  const text = JSON.stringify(body) + '\n';
  const changed = readOr(file, null) !== text;
  if (changed) {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, text);
  }
  return { changed };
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

// Sync now, then every intervalMs, and whenever refresh() is called. A call while a
// sync runs queues one more, so an edit made mid-sync is never missed. Re-patches the
// client when the tiers changed or a client rebuild left the tables unpatched. A
// failed sync keeps the last good tiers. Returns { done, refresh(), stop() }.
function startTierSync({
  apiBase,
  fetchImpl = fetch,
  file = TIERS_FILE,
  bansFile = BANS_FILE,
  tablesFile = TABLES_FILE,
  patch = runPatch,
  intervalMs = SYNC_INTERVAL_MS,
  log = console.log,
}) {
  let running = null;
  let again = false;
  const once = async () => {
    try {
      const { changed, count, counts } = await syncTiers({ apiBase, fetchImpl, file });
      if (changed) log(`[tiers] synced ${count} mons from the site ${JSON.stringify(counts)}`);
      if (changed || !tablesPatched(tablesFile)) {
        await patch();
        log('[tiers] patched the teambuilder tables');
      }
    } catch (e) {
      log(`[tiers] sync failed, keeping the last tiers: ${e.message}`);
    }
  };
  const onceBans = async () => {
    try {
      const { changed } = await syncBans({ apiBase, fetchImpl, file: bansFile });
      if (changed) log('[bans] synced the league move and item bans from the site');
    } catch (e) {
      log(`[bans] sync failed, keeping the last bans: ${e.message}`);
    }
  };
  const loop = async () => {
    do {
      again = false;
      await once();
      await onceBans();
    } while (again);
  };
  const tick = () => {
    if (running) {
      again = true;
      return running;
    }
    running = loop().finally(() => { running = null; });
    return running;
  };
  const done = tick();
  const timer = setInterval(tick, intervalMs);
  if (timer.unref) timer.unref();
  return { done, refresh: tick, stop: () => clearInterval(timer) };
}

module.exports = { TIERS_FILE, TIERS_PATH, BANS_FILE, BANS_PATH, readTiers, formatTiers, syncTiers, syncBans, tablesPatched, startTierSync };
