'use strict';

const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const http = require('node:http');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const test = require('node:test');
const vm = require('node:vm');

const { megaSprites } = require('../lib/mega-sprites');
const { newMegas, serebiiArt, patchSprites, MANIFEST, ICON_SHEET } = require('../scripts/patch-client-sprites');

const CLIENT = path.join(__dirname, '..', 'client', 'play.pokemonshowdown.com');
const ICON_W = 40;
const ICON_H = 30;
const ICON_COLUMNS = 12;
const SERVER_START_MS = 15000;

function png(w, h) {
  const b = Buffer.alloc(24);
  Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]).copy(b, 0);
  b.write('IHDR', 12, 'latin1');
  b.writeUInt32BE(w, 16);
  b.writeUInt32BE(h, 20);
  return b;
}

function gif(w, h) {
  const b = Buffer.alloc(10);
  b.write('GIF89a', 0, 'latin1');
  b.writeUInt16LE(w, 6);
  b.writeUInt16LE(h, 8);
  return b;
}

const meta = (w, h, v = 'abc') => ({ w, h, v });
const FULL = {
  spriteid: 'clefable-mega',
  anim: { front: { w: 188, h: 101 }, back: { w: 181, h: 114 } },
  sets: {
    'gen5': meta(96, 96, 'g'), 'gen5-shiny': meta(96, 96, 'gs'), 'gen5-back': meta(96, 96, 'gb'), 'gen5-back-shiny': meta(96, 96, 'gbs'),
    'ani': meta(200, 110, 'a'), 'ani-shiny': meta(200, 110, 'as'), 'ani-back': meta(190, 120, 'ab'), 'ani-back-shiny': meta(190, 120, 'abs'),
    'dex': meta(120, 120, 'd'), 'dex-shiny': meta(120, 120, 'ds'),
  },
};
const GEN5_ONLY = { spriteid: 'absol-megaz', sets: { 'gen5': meta(96, 96, 'g'), 'gen5-shiny': meta(96, 96, 'gs') } };
const ANI_ONLY = { spriteid: 'raichu-megax', anim: { front: { w: 86, h: 90 } }, sets: { 'ani': meta(86, 90, 'a') } };
const ART_ONLY = { spriteid: 'zeraora-mega', sets: {}, art: meta(250, 250, 'z') };
const NOTHING = { spriteid: 'magearna-originalmega', sets: {} };

const battle = (entry, opts) => megaSprites.resolveBattleSprite(entry, Object.assign({ front: true, shiny: false, animated: true }, opts));

test('battle: Showdown\'s gif with its pokedex-mini dims, unpixelated', () => {
  assert.deepEqual(battle(FULL), { url: '/sprites/ani/clefable-mega.gif?v=a', w: 188, h: 101, pixelated: false });
  assert.deepEqual(battle(FULL, { front: false, shiny: true }), { url: '/sprites/ani-back-shiny/clefable-mega.gif?v=abs', w: 181, h: 114, pixelated: false });
});

test('battle: animations off picks the pixelated gen-5 png', () => {
  assert.deepEqual(battle(FULL, { animated: false, front: false }), { url: '/sprites/gen5-back/clefable-mega.png?v=gb', w: 96, h: 96, pixelated: true });
});

test('battle: a missing back stands in with the front, a missing shiny with the plain sprite', () => {
  assert.equal(battle(GEN5_ONLY, { front: false }).url, '/sprites/gen5/absol-megaz.png?v=g');
  assert.equal(battle(GEN5_ONLY, { front: false, shiny: true }).url, '/sprites/gen5-shiny/absol-megaz.png?v=gs');
  assert.equal(battle(ANI_ONLY, { shiny: true }).url, '/sprites/ani/raichu-megax.gif?v=a');
});

test('battle: a gif-only mega still shows its gif with animations off', () => {
  assert.deepEqual(battle(ANI_ONLY, { animated: false, front: false }), { url: '/sprites/ani/raichu-megax.gif?v=a', w: 86, h: 90, pixelated: false });
});

test('battle: the Z-A art scaled to battle size, or nothing at all', () => {
  assert.deepEqual(battle(ART_ONLY, { front: false }), { url: '/sprites/zst-mega-art/zeraora-mega.png?v=z', w: 120, h: 120, pixelated: false });
  assert.equal(battle(NOTHING), null);
});

test('teambuilder: the gen-5 png where Showdown puts it', () => {
  assert.deepEqual(megaSprites.resolveTeambuilderSprite(FULL, true),
    { url: '/sprites/gen5-shiny/clefable-mega.png?v=gs', w: 96, h: 96, x: 10, y: 5, pixelated: true });
});

test('teambuilder: anything else fitted into the 96px box, centred on its floor', () => {
  assert.deepEqual(megaSprites.resolveTeambuilderSprite(ANI_ONLY, false),
    { url: '/sprites/ani/raichu-megax.gif?v=a', w: 86, h: 90, x: 15, y: 11, pixelated: false });
  assert.deepEqual(megaSprites.resolveTeambuilderSprite(ART_ONLY, false),
    { url: '/sprites/zst-mega-art/zeraora-mega.png?v=z', w: 96, h: 96, x: 10, y: 5, pixelated: false });
  assert.equal(megaSprites.resolveTeambuilderSprite(NOTHING, false), null);
});

test('imageSize reads PNG and GIF headers and nothing else', () => {
  assert.deepEqual(megaSprites.imageSize(png(480, 4110)), { w: 480, h: 4110 });
  assert.deepEqual(megaSprites.imageSize(gif(86, 90)), { w: 86, h: 90 });
  assert.equal(megaSprites.imageSize(Buffer.from('<html>not found</html>')), null);
});

test('newMegas takes the engine\'s gen-9 megas and the custom ones it lacks', () => {
  const Dex = { species: { all: () => [
    { id: 'clefablemega', spriteid: 'clefable-mega', num: 36, forme: 'Mega', gen: 9 },
    { id: 'meowsticmmega', spriteid: 'meowstic-mmega', num: 678, forme: 'M-Mega', gen: 9 },
    { id: 'charizardmegax', spriteid: 'charizard-megax', num: 6, forme: 'Mega-X', gen: 6 },
    { id: 'clefable', spriteid: 'clefable', num: 36, forme: '', gen: 1 },
  ] } };
  const custom = { Pokedex: { raichumegax: { name: 'Raichu-Mega-X', baseSpecies: 'Raichu', forme: 'Mega-X', num: 26 } } };
  assert.deepEqual(newMegas(Dex, custom).map((m) => [m.id, m.spriteid]),
    [['clefablemega', 'clefable-mega'], ['meowsticmmega', 'meowstic-mmega'], ['raichumegax', 'raichu-megax']]);
});

test('serebiiArt keys by padded dex and mega suffix', () => {
  assert.equal(serebiiArt({ num: 26, forme: 'Mega-X' }), 'https://www.serebii.net/legendsz-a/pokemon/026-mx.png');
  assert.equal(serebiiArt({ num: 807, forme: 'Mega' }), 'https://www.serebii.net/legendsz-a/pokemon/807-m.png');
  assert.equal(serebiiArt({ num: 801, forme: 'Original-Mega' }), 'https://www.serebii.net/legendsz-a/pokemon/801-mo.png');
  assert.equal(serebiiArt({ num: 978, forme: 'Droopy-Mega' }), null);
});

// A CDN that answers from a table, 404 for anything else.
function fakeFetch(table) {
  const asked = [];
  const impl = async (url) => {
    asked.push(url);
    const body = table[url];
    if (body instanceof Error) return { ok: false, status: 503, arrayBuffer: async () => new ArrayBuffer(0) };
    if (body === undefined) return { ok: false, status: 404, arrayBuffer: async () => new ArrayBuffer(0) };
    const bytes = Buffer.from(body);
    return { ok: true, status: 200, arrayBuffer: async () => bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.length) };
  };
  return { impl, asked };
}

const CDN = 'https://cdn.test/';
const ICONS = 'var BattlePokemonIconIndexes={clefablemega:1404};var BattlePokemonIconIndexesLeft={};';

function tempClient(icons = ICONS) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'mega-sprites-'));
  fs.mkdirSync(path.join(dir, 'js'));
  fs.writeFileSync(path.join(dir, 'js', 'battle-dex-data.js'), icons);
  return dir;
}

const MEGAS = [
  { id: 'clefablemega', spriteid: 'clefable-mega', num: 36, forme: 'Mega' },
  { id: 'zeraoramega', spriteid: 'zeraora-mega', num: 807, forme: 'Mega' },
  { id: 'magearnaoriginalmega', spriteid: 'magearna-originalmega', num: 801, forme: 'Original-Mega' },
];

function upstream(extra = {}) {
  return Object.assign({
    [`${CDN}data/pokedex-mini.js`]: 'exports.BattlePokemonSprites = {clefablemega:{num:36,front:{w:188,h:101},back:{w:181,h:114}}};',
    [`${CDN}js/battle-dex-data.js`]: ICONS,
    [`${CDN}sprites/gen5/clefable-mega.png`]: png(96, 96),
    [`${CDN}sprites/ani/clefable-mega.gif`]: gif(188, 101),
    [`${CDN}sprites/${ICON_SHEET}`]: png(480, 4110),
    'https://www.serebii.net/legendsz-a/pokemon/807-m.png': png(250, 250),
  }, extra);
}

test('patchSprites stores what upstream has and records it in the manifest', async () => {
  const client = tempClient();
  const cdn = fakeFetch(upstream());
  const manifest = await patchSprites({ fetchImpl: cdn.impl, client, cdn: CDN, megas: MEGAS, log: () => {} });

  const gen5 = fs.readFileSync(path.join(client, 'sprites', 'gen5', 'clefable-mega.png'));
  assert.deepEqual(gen5, png(96, 96));
  const v = crypto.createHash('sha1').update(gen5).digest('hex').slice(0, 10);
  assert.deepEqual(manifest.megas.clefablemega.sets.gen5, { w: 96, h: 96, v });
  assert.deepEqual(Object.keys(manifest.megas.clefablemega.sets).sort(), ['ani', 'gen5']);
  assert.deepEqual(manifest.megas.clefablemega.anim, { front: { w: 188, h: 101 }, back: { w: 181, h: 114 } });
  assert.equal(manifest.megas.clefablemega.art, undefined);
  assert.deepEqual(manifest.megas.zeraoramega.art.w, 250);
  assert.ok(fs.existsSync(path.join(client, 'sprites', 'zst-mega-art', 'zeraora-mega.png')));
  assert.deepEqual(manifest.megas.magearnaoriginalmega, { spriteid: 'magearna-originalmega', sets: {} });
  assert.deepEqual({ w: manifest.iconSheet.w, h: manifest.iconSheet.h }, { w: 480, h: 4110 });
  assert.deepEqual(JSON.parse(fs.readFileSync(path.join(client, 'sprites', MANIFEST), 'utf8')), manifest);
  assert.ok(!cdn.asked.some((u) => u.includes('serebii') && u.includes('036')), 'no art fetched for a mega Showdown draws');
});

test('patchSprites refuses an icon sheet whose indexes differ from the pinned client', async () => {
  const client = tempClient('var BattlePokemonIconIndexes={clefablemega:1405};var BattlePokemonIconIndexesLeft={};');
  const cdn = fakeFetch(upstream());
  await assert.rejects(patchSprites({ fetchImpl: cdn.impl, client, cdn: CDN, megas: MEGAS, log: () => {} }), /icon indexes differ/);
  assert.ok(!fs.existsSync(path.join(client, 'sprites', ICON_SHEET)));
  assert.ok(!fs.existsSync(path.join(client, 'sprites', MANIFEST)));
});

test('patchSprites stops on an upstream error rather than recording a gap', async () => {
  const client = tempClient();
  const cdn = fakeFetch(upstream({ [`${CDN}sprites/gen5-back/clefable-mega.png`]: new Error('down') }));
  await assert.rejects(patchSprites({ fetchImpl: cdn.impl, client, cdn: CDN, megas: MEGAS, log: () => {} }), /HTTP 503/);
  assert.ok(!fs.existsSync(path.join(client, 'sprites', MANIFEST)));
});

test('patchSprites rejects a sprite that is not an image', async () => {
  const client = tempClient();
  const cdn = fakeFetch(upstream({ [`${CDN}sprites/dex/clefable-mega.png`]: '<html>oops</html>' }));
  await assert.rejects(patchSprites({ fetchImpl: cdn.impl, client, cdn: CDN, megas: MEGAS, log: () => {} }), /not a PNG or GIF/);
});

// The real client, once scripts/patch-client-sprites.js has run against it.
const manifestPath = path.join(CLIENT, 'sprites', MANIFEST);
const patched = fs.existsSync(manifestPath);

test('every new mega in the engine is in the patched client, each file on disk as recorded', { skip: !patched && 'client not patched' }, () => {
  const { requireEngine } = require('../lib/engine');
  const megas = newMegas(requireEngine('dist/sim').Dex, require('../showdown-config/custom-megas.js'));
  const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
  for (const mega of megas) {
    const entry = manifest.megas[mega.id];
    assert.ok(entry, `${mega.id} missing from the manifest`);
    for (const [set, m] of Object.entries(entry.sets)) {
      const bytes = fs.readFileSync(path.join(CLIENT, megaSprites.spritePath(set, entry.spriteid)));
      assert.deepEqual(megaSprites.imageSize(bytes), { w: m.w, h: m.h }, `${set}/${entry.spriteid}`);
      assert.equal(crypto.createHash('sha1').update(bytes).digest('hex').slice(0, 10), m.v, `${set}/${entry.spriteid} changed since the manifest`);
    }
  }
});

test('every new mega\'s icon lies inside the local icon sheet', { skip: !patched && 'client not patched' }, () => {
  const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
  const context = {};
  vm.runInNewContext(fs.readFileSync(path.join(CLIENT, 'js', 'battle-dex-data.js'), 'utf8'), context);
  const sheet = megaSprites.imageSize(fs.readFileSync(path.join(CLIENT, 'sprites', ICON_SHEET)));
  assert.deepEqual(sheet, { w: manifest.iconSheet.w, h: manifest.iconSheet.h });
  const cells = (sheet.w / ICON_W) * (sheet.h / ICON_H);
  assert.equal(sheet.w / ICON_W, ICON_COLUMNS);
  for (const id of Object.keys(manifest.megas)) {
    const index = context.BattlePokemonIconIndexes[id];
    assert.ok(Number.isInteger(index) && index < cells, `${id} icon ${index} outside ${cells} cells`);
  }
});

async function freePort() {
  return new Promise((resolve, reject) => {
    const s = net.createServer().listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => resolve(port)); });
    s.on('error', reject);
  });
}

function request(port, url) {
  return new Promise((resolve, reject) => {
    http.get({ host: '127.0.0.1', port, path: url }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => resolve({ status: res.statusCode, headers: res.headers, body: Buffer.concat(chunks) }));
    }).on('error', reject);
  });
}

test('serve-client wires the local mega sprites into the shell and the Dex', { skip: !patched && 'client not patched' }, async (t) => {
  const port = await freePort();
  const child = spawn(process.execPath, [path.join(__dirname, '..', 'scripts', 'serve-client.js')], {
    env: Object.assign({}, process.env, { PORT: String(port), TIER_SYNC: 'off' }), stdio: ['ignore', 'pipe', 'inherit'],
  });
  t.after(() => child.kill());
  await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error('serve-client did not start')), SERVER_START_MS);
    child.stdout.on('data', (d) => { if (/serve-client\] http/.test(d)) { clearTimeout(timer); resolve(); } });
    child.on('exit', (code) => reject(new Error(`serve-client exited ${code}`)));
  });

  const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
  const clefable = manifest.megas.clefablemega;
  const versioned = await request(port, `/sprites/gen5/clefable-mega.png?v=${clefable.sets.gen5.v}`);
  assert.equal(versioned.status, 200);
  assert.equal(versioned.headers['content-type'], 'image/png');
  assert.match(versioned.headers['cache-control'], /immutable/);
  assert.equal((await request(port, '/sprites/gen5/clefable-mega.png')).headers['cache-control'], 'no-cache');

  const shell = (await request(port, '/')).body.toString('utf8');
  const scripts = [...shell.matchAll(/<script>([\s\S]*?)<\/script>/g)].map((m) => m[1]);
  const lib = scripts.findIndex((s) => s.includes('resolveBattleSprite') && s.includes('module.exports'));
  assert.ok(lib >= 0, 'mega sprite lib inlined');

  // Run the two injected scripts against a stand-in for the client's Dex.
  const CDN_PREFIX = 'https://play.pokemonshowdown.com/';
  class Dex {
    constructor() { this.resourcePrefix = CDN_PREFIX; this.afdMode = false; }
    prefs() { return false; }
    getSpriteData(p, front) { return { url: `${CDN_PREFIX}sprites/gen5${front ? '' : '-back'}/x.png`, w: 96, h: 96, pixelated: true, shiny: false }; }
    getTeambuilderSpriteData() { return { pixelated: true }; }
    getTeambuilderSprite() { return 'original'; }
    getPokemonIcon() { return `background:transparent url(${CDN_PREFIX}sprites/pokemonicons-sheet.png?v22) no-repeat scroll -0px -0px`; }
  }
  const window = { Dex: new Dex() };
  const context = vm.createContext({ window, document: { addEventListener() {} }, setInterval, clearInterval, setTimeout });
  context.globalThis = context;
  vm.runInContext(scripts[lib], context);
  window.megaSprites = context.megaSprites;
  vm.runInContext(scripts[lib + 1], context);

  const front = window.Dex.getSpriteData('Clefable-Mega', true);
  assert.equal(front.url, `/sprites/ani/clefable-mega.gif?v=${clefable.sets.ani.v}`);
  assert.deepEqual([front.w, front.h, front.pixelated], [clefable.anim.front.w, clefable.anim.front.h, false]);
  assert.equal(window.Dex.getSpriteData('Clefable', true).url, `${CDN_PREFIX}sprites/gen5/x.png`);
  assert.match(window.Dex.getTeambuilderSprite({ species: 'Clefable-Mega' }), /url\(\/sprites\/gen5\/clefable-mega\.png\?v=/);
  assert.equal(window.Dex.getTeambuilderSprite({ species: 'Clefable' }), 'original');
  assert.equal(window.Dex.getPokemonIcon('clefable'),
    `background:transparent url(/sprites/pokemonicons-sheet.png?v=${manifest.iconSheet.v}) no-repeat scroll -0px -0px`);
});
