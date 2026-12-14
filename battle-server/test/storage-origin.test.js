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
const STORAGE = '/js/oldclient/storage.js';
const CONFIG = '/config/config.js';
const LIVE_ORIGIN = 'https://play.loomhozer.ca';
const SERVER_START_MS = 15000;
const HTTP_OK = 200;
const ORIGIN_ASSIGNMENT = /^Storage\.origin\s*=[^;]*;/m;
const SAME_ORIGIN_TEST = /\}\s*else if\s*\((location\.protocol[^)]*===\s*Storage\.origin)\)\s*\{\s*\/\/ Same origin/;
const hasClient = fs.existsSync(path.join(ROOT, STORAGE)) && fs.existsSync(path.join(ROOT, CONFIG));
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
      res.on('end', () => resolve({ status: res.statusCode, body }));
    }).on('error', reject);
  });
}

// Runs the served config.js and storage.js's own Storage.origin line for a page at
// `origin`, then the very test initPrefs uses to decide it can keep teams locally.
// False there means the cross-origin iframe path: "Error loading teams" and the
// insecure teambuilding warning.
function isSameOrigin(config, storage, origin) {
  const url = new URL(origin);
  const location = { protocol: url.protocol, hostname: url.hostname, host: url.host, origin: url.origin, href: url.href, search: '', hash: '', pathname: '/' };
  const window = { location, document: { location }, navigator: { userAgent: '' }, Storage: {} };
  window.window = window;
  vm.createContext(window);
  vm.runInContext(config, window);
  const assignment = ORIGIN_ASSIGNMENT.exec(storage);
  const sameOrigin = SAME_ORIGIN_TEST.exec(storage);
  assert.ok(assignment, 'storage.js no longer assigns Storage.origin, update this test');
  assert.ok(sameOrigin, 'storage.js initPrefs no longer has its same-origin test, update this test');
  vm.runInContext(assignment[0], window);
  return vm.runInContext(sameOrigin[1], window);
}

test('the client over http on loopback keeps its teams locally', { skip }, async (t) => {
  const port = await startServer(t);
  const config = await get(port, CONFIG);
  const storage = await get(port, STORAGE);
  assert.equal(config.status, HTTP_OK);
  assert.equal(storage.status, HTTP_OK);
  for (const origin of [`http://127.0.0.1:${port}`, `http://localhost:${port}`])
    assert.ok(isSameOrigin(config.body, storage.body, origin), `${origin} takes the cross-origin path, so teams never load`);
});

test('the live https client still counts as same origin', { skip }, async (t) => {
  const port = await startServer(t);
  const { body: config } = await get(port, CONFIG);
  const { body: storage } = await get(port, STORAGE);
  assert.ok(isSameOrigin(config, storage, LIVE_ORIGIN));
});
