'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const http = require('http');
const net = require('net');
const path = require('path');
const vm = require('vm');
const { spawn } = require('child_process');

const ROOT = path.join(__dirname, '..', 'client', 'play.pokemonshowdown.com');
const SERVE_CLIENT = path.join(__dirname, '..', 'scripts', 'serve-client.js');
const CDN = 'https://play.pokemonshowdown.com/';
const LIVE_ORIGIN = 'https://play.loomhozer.ca';
const SERVER_START_MS = 15000;
const HTTP_OK = 200;
const HTTP_FOUND = 302;
const HTTP_NOT_FOUND = 404;
const DEX_DATA = ['data/pokedex.js', 'data/items.js'];
const hasClient = fs.existsSync(path.join(ROOT, 'index-old.html')) && fs.existsSync(path.join(ROOT, 'config', 'config.js'));
const skip = hasClient ? false : 'no client checkout';

function freePort() {
  return new Promise((resolve, reject) => {
    const s = net.createServer().listen(0, '127.0.0.1', () => {
      const { port } = s.address();
      s.close(() => resolve(port));
    });
    s.on('error', reject);
  });
}

async function startServer(t) {
  const port = await freePort();
  const child = spawn(process.execPath, [SERVE_CLIENT], {
    env: Object.assign({}, process.env, { PORT: String(port), TIER_SYNC: 'off' }),
    stdio: ['ignore', 'pipe', 'inherit'],
  });
  t.after(() => child.kill());
  await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error('serve-client did not start')), SERVER_START_MS);
    child.stdout.on('data', (d) => {
      if (/serve-client\] http/.test(d)) {
        clearTimeout(timer);
        resolve();
      }
    });
    child.on('exit', (code) => reject(new Error(`serve-client exited ${code}`)));
  });
  return port;
}

function get(port, urlPath) {
  return new Promise((resolve, reject) => {
    http.get({ host: '127.0.0.1', port, path: urlPath }, (res) => {
      let body = '';
      res.setEncoding('utf8');
      res.on('data', (c) => { body += c; });
      res.on('end', () => resolve({ status: res.statusCode, headers: res.headers, body }));
    }).on('error', reject);
  });
}

// The scripts that run up to the Dex the rest of the client reads: config.js,
// battledata.js, and whatever the server put inline right after battledata.js.
function scriptsThroughDex(shell) {
  const tags = [...shell.matchAll(/<script([^>]*)>([\s\S]*?)<\/script>/gi)];
  const srcOf = (attrs) => (/\bsrc=["']([^"']+)["']/i.exec(attrs) || [])[1];
  const local = (src) => fs.readFileSync(path.join(ROOT, src.replace(/^\/\/play\.pokemonshowdown\.com/, '').split('?')[0]), 'utf8');
  const config = tags.find(([, attrs]) => /config\/config\.js/.test(srcOf(attrs) || ''));
  const dexAt = tags.findIndex(([, attrs]) => /\/js\/battledata\.js/.test(srcOf(attrs) || ''));
  assert.ok(config, 'the shell loads config.js');
  assert.ok(dexAt >= 0, 'the shell loads battledata.js');
  const scripts = [local(srcOf(config[1])), local(srcOf(tags[dexAt][1]))];
  for (const [, attrs, body] of tags.slice(dexAt + 1)) {
    if (srcOf(attrs))
      break;
    scripts.push(body);
  }
  return scripts.concat(DEX_DATA.map((f) => fs.readFileSync(path.join(ROOT, f), 'utf8')));
}

function dexAt(shell, origin) {
  const url = new URL(origin);
  const location = { protocol: url.protocol, hostname: url.hostname, host: url.host, origin: url.origin, href: url.href, search: '', hash: '', pathname: '/' };
  const window = { location, document: { location }, navigator: { userAgent: '' } };
  window.window = window;
  vm.createContext(window);
  for (const code of scriptsThroughDex(shell))
    vm.runInContext(code, window);
  return (expr) => vm.runInContext(expr, window);
}

const urlsIn = (text) => [...String(text).matchAll(/(?:https?:)?\/\/[^"')\s]+/g)].map(([u]) => u);

// Every asset url the client builds must be one something can serve: the CDN, or our
// own origin for a file we keep on disk.
function assertReachable(url, origin) {
  const absolute = new URL(url, origin).href;
  if (absolute.startsWith(CDN))
    return;
  assert.ok(absolute.startsWith(origin + '/'), `${url} goes to neither the CDN nor ${origin}`);
  const file = decodeURIComponent(new URL(absolute).pathname);
  assert.ok(fs.existsSync(path.join(ROOT, file)), `${url} points at our host, which has no ${file}`);
}

async function assertDexAssetsReachable(t, originFor) {
  const port = await startServer(t);
  const origin = originFor(port);
  const { body: shell } = await get(port, '/teambuilder');
  const run = dexAt(shell, origin);
  const built = [
    run('Dex.getTypeIcon("Fire")'),
    run('Dex.getTypeIcon("Dragon")'),
    run('Dex.getCategoryIcon("Physical")'),
    run('Dex.getItemIcon("Assault Vest")'),
    run('Dex.getTeambuilderSprite({ species: "Gouging Fire" })'),
    run('Dex.getTeambuilderSprite({ species: "Garchomp" })'),
    run('Dex.resolveAvatar("lucas")'),
    run('Dex.fxPrefix') + 'bg-space.jpg',
  ];
  for (const html of built) {
    const urls = urlsIn(html);
    assert.ok(urls.length, `no url in ${html}`);
    for (const url of urls)
      assertReachable(url, origin);
  }
}

test('every sprite the live teambuilder builds is reachable', { skip }, async (t) => {
  await assertDexAssetsReachable(t, () => LIVE_ORIGIN);
});

test('every sprite the localhost teambuilder builds is reachable', { skip }, async (t) => {
  await assertDexAssetsReachable(t, (port) => `http://127.0.0.1:${port}`);
});

// Animations and the sample sets build their urls from Config.routes.client, our host,
// not from Dex, so a file we keep no copy of is sent on to the CDN.
test('a sprite we keep no copy of is redirected to the CDN', { skip }, async (t) => {
  const port = await startServer(t);
  for (const asset of ['/sprites/gen6bgs/bg-icecave.jpg', '/sprites/types/Fire.png', '/sprites/itemicons-sheet.png?v1', '/data/sets/gen9ou.json']) {
    assert.ok(!fs.existsSync(path.join(ROOT, asset.split('?')[0])), `${asset} is on disk, pick another`);
    const res = await get(port, asset);
    assert.equal(res.status, HTTP_FOUND, `${asset} should redirect`);
    assert.equal(res.headers.location, CDN + asset.slice(1));
  }
});

test('fx and sprites we keep are still served from our copy', { skip }, async (t) => {
  const port = await startServer(t);
  const mega = fs.readdirSync(path.join(ROOT, 'sprites', 'gen5'))[0];
  for (const asset of ['/fx/bg-space.jpg', `/sprites/gen5/${mega}`])
    assert.equal((await get(port, asset)).status, HTTP_OK, `${asset} should be served locally`);
});

test('a missing file outside the CDN-backed folders still 404s', { skip }, async (t) => {
  const port = await startServer(t);
  assert.equal((await get(port, '/js/no-such-file.js')).status, HTTP_NOT_FOUND);
});

// Move backgrounds, battle sounds and sample sets build "https://" + Config.routes.client,
// which on localhost drops the port and the http scheme the page was served over.
test('asset urls built from Config.routes.client follow the page origin', { skip }, async (t) => {
  const port = await startServer(t);
  const hostBuilt = /(["'])https:\/\/\1\s*\+\s*Config\.routes\.client/;
  for (const file of ['/js/battle-animations-moves.js', '/js/battle-sound.js', '/js/oldclient/client-teambuilder.js']) {
    assert.ok(hostBuilt.test(fs.readFileSync(path.join(ROOT, file), 'utf8')), `${file} on disk no longer builds urls from Config.routes.client, update this test`);
    const { status, body } = await get(port, file);
    assert.equal(status, HTTP_OK);
    assert.ok(!hostBuilt.test(body), `${file} still builds asset urls from Config.routes.client`);
  }
});
