'use strict';

// Brings the sprites of the megas newer than our pinned client into the client itself.
//
// Showdown keeps drawing sprites for the Legends Z-A and gen-9 megas, but the pinned
// client only knows the ones that existed when it was built, so it hotlinked whatever
// the CDN had (often nothing) and its pokemon icon sheet drifted with upstream's. This
// downloads every set upstream has for each of those megas into the client's sprites/
// folder, records what it found in sprites/mega-sprites.json (sizes, content hashes and
// upstream's own animated dims), keeps the Z-A artwork for a mega Showdown has no sprite
// for, and copies the icon sheet once upstream's icon indexes are proven identical to
// the pinned client's. serve-client.js reads the manifest (lib/mega-sprites.js resolves).
//
// Re-run after every `node build` of the client, and whenever upstream redraws a mega.
//
//   node scripts/patch-client-sprites.js

const crypto = require('crypto');
const fs = require('fs');
const path = require('path');
const vm = require('vm');
const { SHOWDOWN_CDN } = require('../lib/client-shell');
const { megaSprites } = require('../lib/mega-sprites');

const CLIENT = path.join(__dirname, '..', 'client', 'play.pokemonshowdown.com');
const CDN = SHOWDOWN_CDN;
const SEREBII_ART = 'https://www.serebii.net/legendsz-a/pokemon/';
const MANIFEST = 'mega-sprites.json';
const ICON_SHEET = 'pokemonicons-sheet.png';
const CONCURRENCY = 6;
const HASH_LENGTH = 10;
const DEX_DIGITS = 3;
const FIRST_NEW_MEGA_GEN = 9;
const NOT_FOUND = 404;
const MEGA_FORME = /(^|-)Mega(-[XYZ])?$/;
const ART_SUFFIX = { 'Mega': '-m', 'Mega-X': '-mx', 'Mega-Y': '-my', 'Mega-Z': '-mz', 'Original-Mega': '-mo' };

const toID = (s) => ('' + (s || '')).toLowerCase().replace(/[^a-z0-9]+/g, '');
const versionOf = (bytes) => crypto.createHash('sha1').update(bytes).digest('hex').slice(0, HASH_LENGTH);

// The megas newer than the pinned client: the engine's gen-9 ones (Z-A and Champions)
// plus the league's custom megas, which the engine only gains once showdown.js runs.
function newMegas(Dex, customMegas) {
  const byId = new Map();
  for (const s of Dex.species.all())
    if (MEGA_FORME.test(s.forme || '') && s.gen >= FIRST_NEW_MEGA_GEN)
      byId.set(s.id, { id: s.id, spriteid: s.spriteid, num: s.num, forme: s.forme });
  for (const sp of Object.values((customMegas && customMegas.Pokedex) || {})) {
    const id = toID(sp.name);
    if (!byId.has(id))
      byId.set(id, { id, spriteid: `${toID(sp.baseSpecies)}-${toID(sp.forme)}`, num: sp.num, forme: sp.forme });
  }
  return [...byId.values()].sort((a, b) => a.id.localeCompare(b.id));
}

function serebiiArt(mega) {
  const suffix = ART_SUFFIX[mega.forme];
  return suffix ? `${SEREBII_ART}${String(mega.num).padStart(DEX_DIGITS, '0')}${suffix}.png` : null;
}

// Runs a data file's top-level assignments in a bare context and returns its globals.
function evaluate(source) {
  const context = { exports: {}, window: {} };
  vm.runInNewContext(source, context);
  return Object.assign({}, context, context.exports, context.window);
}

async function get(fetchImpl, url) {
  const res = await fetchImpl(url);
  if (res.status === NOT_FOUND) return null;
  if (!res.ok) throw new Error(`${url}: HTTP ${res.status}`);
  return Buffer.from(await res.arrayBuffer());
}

async function pool(items, worker) {
  let next = 0;
  const run = async () => { while (next < items.length) await worker(items[next++]); };
  await Promise.all(Array.from({ length: Math.min(CONCURRENCY, items.length) }, run));
}

function write(file, bytes) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const tmp = `${file}.${process.pid}.tmp`;
  fs.writeFileSync(tmp, bytes);
  fs.renameSync(tmp, file);
}

function sameIcons(local, upstream) {
  const keys = ['BattlePokemonIconIndexes', 'BattlePokemonIconIndexesLeft'];
  return keys.every((k) => JSON.stringify(local[k] || {}) === JSON.stringify(upstream[k] || {}));
}

async function patchSprites({ fetchImpl = fetch, client = CLIENT, cdn = CDN, megas, log = console.log }) {
  const sprites = path.join(client, 'sprites');
  const mini = evaluate((await get(fetchImpl, `${cdn}data/pokedex-mini.js`)).toString('utf8')).BattlePokemonSprites || {};
  const manifest = { megas: {} };
  const jobs = [];
  for (const mega of megas) {
    const entry = { spriteid: mega.spriteid, sets: {} };
    const dims = mini[mega.id];
    if (dims && (dims.front || dims.back)) entry.anim = JSON.parse(JSON.stringify({ front: dims.front, back: dims.back }));
    manifest.megas[mega.id] = entry;
    for (const { set, ext } of megaSprites.SPRITE_SETS) jobs.push({ mega, entry, set, url: `${cdn}sprites/${set}/${mega.spriteid}.${ext}` });
  }

  await pool(jobs, async ({ entry, set, url }) => {
    const bytes = await get(fetchImpl, url);
    if (!bytes) return;
    const size = megaSprites.imageSize(bytes);
    if (!size) throw new Error(`${url}: not a PNG or GIF`);
    write(path.join(client, megaSprites.spritePath(set, entry.spriteid)), bytes);
    entry.sets[set] = { w: size.w, h: size.h, v: versionOf(bytes) };
  });

  const bare = megas.filter((m) => Object.keys(manifest.megas[m.id].sets).length === 0);
  await pool(bare, async (mega) => {
    const url = serebiiArt(mega);
    const bytes = url && await get(fetchImpl, url);
    const size = bytes && megaSprites.imageSize(bytes);
    if (!size) { log(`[patch-client-sprites] ${mega.id}: no sprite upstream and no Z-A art`); return; }
    write(path.join(client, megaSprites.spritePath(megaSprites.ART_SET, mega.spriteid)), bytes);
    manifest.megas[mega.id].art = { w: size.w, h: size.h, v: versionOf(bytes) };
  });

  const localIcons = evaluate(fs.readFileSync(path.join(client, 'js', 'battle-dex-data.js'), 'utf8'));
  const upstreamIcons = evaluate((await get(fetchImpl, `${cdn}js/battle-dex-data.js`)).toString('utf8'));
  if (!sameIcons(localIcons, upstreamIcons))
    throw new Error('upstream icon indexes differ from the pinned client: rebuild the client before taking its icon sheet');
  const sheet = await get(fetchImpl, `${cdn}sprites/${ICON_SHEET}`);
  const sheetSize = sheet && megaSprites.imageSize(sheet);
  if (!sheetSize) throw new Error(`${cdn}sprites/${ICON_SHEET}: missing or not a PNG`);
  write(path.join(sprites, ICON_SHEET), sheet);
  manifest.iconSheet = { w: sheetSize.w, h: sheetSize.h, v: versionOf(sheet) };

  write(path.join(sprites, MANIFEST), JSON.stringify(manifest, null, 1) + '\n');
  const withArt = bare.filter((m) => manifest.megas[m.id].art).length;
  log(`[patch-client-sprites] ${megas.length - bare.length}/${megas.length} megas have Showdown sprites, ${withArt} use Z-A art; icon sheet ${sheetSize.w}x${sheetSize.h}`);
  return manifest;
}

module.exports = { newMegas, serebiiArt, patchSprites, MANIFEST, ICON_SHEET };

if (require.main === module) {
  const { requireEngine } = require('../lib/engine');
  const megas = newMegas(requireEngine('dist/sim').Dex, require('../showdown-config/custom-megas.js'));
  patchSprites({ megas }).catch((e) => { console.error(`[patch-client-sprites] ${e.message}`); process.exitCode = 1; });
}
