'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const test = require('node:test');
const vm = require('node:vm');

const { moveAliasesFrom, expandBans, filterLeagueRows, installLeagueBans, leagueBansScript } = require('../lib/client-league-bans');

const CLIENT_ROOT = path.join(__dirname, '..', 'client', 'play.pokemonshowdown.com');
const SEARCH_SCRIPT = 'js/battle-dex-search.js';
const built = fs.existsSync(path.join(CLIENT_ROOT, ...SEARCH_SCRIPT.split('/')));
const CLIENT_FILES = ['js/battledata.js', 'data/typechart.js', 'data/pokedex.js', 'data/moves.js', 'data/items.js', 'data/abilities.js', 'data/learnsets.js', 'data/teambuilder-tables.js', SEARCH_SCRIPT];
const LEAGUE_FORMAT = 'gen9championsnatdexzstseason4';
const OTHER_FORMAT = 'gen9ou';
const BANS = {
  banned: { moves: ['swagger', 'hiddenpower'], items: ['leftovers'] },
  unbanned: { moves: [], items: ['firegem'] },
};

const ROWS = [
  ['header', 'Popular items'], ['item', 'leftovers'], ['item', 'choicescarf'],
  ['header', 'Items'], ['item', 'airballoon'], ['item', 'leftovers'], ['item', 'lifeorb'],
  ['header', 'Usually useless items'], ['item', 'laxincense'],
];

const ids = (rows, kind) => rows.filter((r) => r[0] === kind).map((r) => r[1]);

test('moveAliasesFrom maps each variant to the move it stands in for', () => {
  const aliases = moveAliasesFrom({
    hiddenpowerfire: { name: 'Hidden Power Fire', placeholderFor: 'Hidden Power' },
    hiddenpowerice: { name: 'Hidden Power Ice', realMove: 'Hidden Power' },
    thunderbolt: { name: 'Thunderbolt' },
  });
  assert.deepEqual(aliases, { hiddenpowerfire: 'hiddenpower', hiddenpowerice: 'hiddenpower' });
});

test('expandBans bans the variants of a banned move and nothing else', () => {
  const aliases = { hiddenpowerfire: 'hiddenpower', weatherballfire: 'weatherball' };
  const expanded = expandBans(BANS, aliases);
  assert.deepEqual(expanded.banned.moves, ['swagger', 'hiddenpower', 'hiddenpowerfire']);
  assert.deepEqual(expanded.banned.items, BANS.banned.items);
  assert.deepEqual(expanded.unbanned, BANS.unbanned);
  assert.deepEqual(BANS.banned.moves, ['swagger', 'hiddenpower'], 'the input is left alone');
});

test('filterLeagueRows drops every banned row and keeps headers and other kinds', () => {
  const out = filterLeagueRows(ROWS, 'item', ['leftovers', 'laxincense'], []);
  assert.deepEqual(ids(out, 'item'), ['choicescarf', 'airballoon', 'lifeorb']);
  assert.deepEqual(ids(out, 'header'), ['Popular items', 'Items', 'Usually useless items']);
  assert.deepEqual(filterLeagueRows([['move', 'swagger'], ['item', 'swagger']], 'move', ['swagger'], []), [['item', 'swagger']]);
});

test('filterLeagueRows lists an unbanned item missing from the results in order under Items, once', () => {
  const out = filterLeagueRows(ROWS, 'item', [], ['firegem', 'lifeorb']);
  const items = out.slice(out.findIndex((r) => r[1] === 'Items') + 1, out.findIndex((r) => r[1] === 'Usually useless items'));
  assert.deepEqual(ids(items, 'item'), ['airballoon', 'firegem', 'leftovers', 'lifeorb']);
  assert.deepEqual(filterLeagueRows(ROWS, 'move', [], ['firegem']), ROWS, 'moves never gain rows');
});

function stubSearch(rows) {
  function Search(format) { this.format = format; }
  Search.prototype.getBaseResults = function () { return rows.slice(); };
  return Search;
}

test('installLeagueBans filters the league formats only, wraps once, and reports missing searches', () => {
  const MoveSearch = stubSearch([['move', 'swagger'], ['move', 'thunderbolt']]);
  const ItemSearch = stubSearch(ROWS);
  assert.equal(installLeagueBans(MoveSearch, ItemSearch, BANS, filterLeagueRows), true);
  assert.equal(installLeagueBans(MoveSearch, ItemSearch, BANS, filterLeagueRows), true);

  assert.deepEqual(ids(new MoveSearch('zstseason4').getBaseResults(), 'move'), ['thunderbolt']);
  assert.ok(!ids(new ItemSearch('zstseason4').getBaseResults(), 'item').includes('leftovers'));
  assert.deepEqual(ids(new MoveSearch('ou').getBaseResults(), 'move'), ['swagger', 'thunderbolt']);

  assert.equal(installLeagueBans(undefined, ItemSearch, BANS, filterLeagueRows), false);
  assert.equal(installLeagueBans(MoveSearch, function () {}, BANS, filterLeagueRows), false);
});

test('the injected script logs an error when the client has no search classes', () => {
  const errors = [];
  const context = vm.createContext({ console: { error: (m) => errors.push(m) } });
  context.window = context;
  vm.runInContext(leagueBansScript(BANS).replace(/<\/?script>/g, ''), context);
  assert.equal(errors.length, 1);
  assert.match(errors[0], /BattleMoveSearch or BattleItemSearch is missing/);
});

test('the injected script cannot be closed early by a ban id', () => {
  const script = leagueBansScript({ banned: { moves: ['</script><b>'], items: [] }, unbanned: { moves: [], items: [] } });
  assert.equal(script.match(/<\/script>/g).length, 1);
});

function loadClient(script) {
  const context = vm.createContext({
    console,
    navigator: { userAgent: '' },
    document: {},
    location: { protocol: 'https:', search: '' },
    Config: { server: {}, routes: { client: 'play.pokemonshowdown.com' } },
  });
  context.window = context;
  context.exports = context;
  for (const file of CLIENT_FILES)
    vm.runInContext(fs.readFileSync(path.join(CLIENT_ROOT, ...file.split('/')), 'utf8'), context, { filename: file });
  if (script) vm.runInContext(script.replace(/<\/?script>/g, ''), context);
  return context;
}

function results(context, kind, format) {
  context.zstArgs = [kind, format];
  const Search = kind === 'move' ? 'BattleMoveSearch' : 'BattleItemSearch';
  return vm.runInContext(
    `new ${Search}(zstArgs[0], zstArgs[1], { species: 'Smeargle', moves: [], item: '' }).getBaseResults()`, context);
}

test('the real teambuilder search hides banned moves and items in league formats and lists unbanned items', { skip: !built && 'client not built' }, () => {
  const stock = loadClient(null);
  const aliases = moveAliasesFrom(stock.BattleMovedex);
  const patched = loadClient(leagueBansScript(expandBans(BANS, aliases)));

  const stockMoves = ids(results(stock, 'move', LEAGUE_FORMAT), 'move');
  assert.ok(stockMoves.includes('swagger'), 'Smeargle learns Swagger in the stock client');
  const leagueMoves = ids(results(patched, 'move', LEAGUE_FORMAT), 'move');
  assert.ok(!leagueMoves.includes('swagger'));
  assert.ok(!leagueMoves.some((id) => aliases[id] === 'hiddenpower'));
  assert.ok(leagueMoves.includes('thunderbolt'));

  const leagueItems = ids(results(patched, 'item', LEAGUE_FORMAT), 'item');
  assert.ok(!leagueItems.includes('leftovers'));
  assert.ok(leagueItems.includes('firegem'));
  assert.ok(!ids(results(stock, 'item', LEAGUE_FORMAT), 'item').includes('firegem'), 'the stock client hides Fire Gem');

  for (const kind of ['move', 'item'])
    assert.equal(JSON.stringify(results(patched, kind, OTHER_FORMAT)), JSON.stringify(results(stock, kind, OTHER_FORMAT)), kind);
});

const SERVER_START_MS = 15000;

function freePort() {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.on('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => resolve(port));
    });
  });
}

async function servedShell(t, bansFile) {
  const port = await freePort();
  const child = spawn(process.execPath, [path.join(__dirname, '..', 'scripts', 'serve-client.js')], {
    env: { ...process.env, PORT: String(port), TIER_SYNC: 'off', LEAGUE_BANS_FILE: bansFile },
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
  return () => new Promise((resolve, reject) => {
    http.get({ host: '127.0.0.1', port, path: '/' }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    }).on('error', reject);
  });
}

test('the served teambuilder carries the synced bans and picks up a new sync on the next load', { skip: !built && 'client not built' }, async (t) => {
  const bansFile = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'league-bans-')), 'bans.json');
  const shell = await servedShell(t, bansFile);
  const aliases = moveAliasesFrom(require(path.join(CLIENT_ROOT, 'data', 'moves.js')).BattleMovedex);

  assert.doesNotMatch(await shell(), /BattleMoveSearch or BattleItemSearch is missing/, 'nothing is injected before the first sync');

  fs.writeFileSync(bansFile, JSON.stringify(BANS));
  assert.ok((await shell()).includes(leagueBansScript(expandBans(BANS, aliases))));

  const edited = { ...BANS, banned: { moves: ['thunderbolt'], items: [] } };
  fs.writeFileSync(bansFile, JSON.stringify(edited));
  assert.ok((await shell()).includes(leagueBansScript(expandBans(edited, aliases))));
});
