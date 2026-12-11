'use strict';

// A coach's Teams-tab nickname for a pick becomes the set's nickname when they add that
// mon to a league team in the teambuilder (rosterNicknames / applyNickname in
// lib/roster-teambuilder.js, run by serve-client.js ROSTER_RESTRICT).

const { test } = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { Dex } = require('../lib/engine').requireEngine();
const { rosterNicknames, applyNickname, nicknameSearchRow } = require('../lib/roster-teambuilder');

const LEAGUE_FORMAT = 'gen9championsnatdexzstseason4';
const OTHER_FORMAT = 'gen9ou';
const dex = Dex.mod('gen9');
const getSpecies = (slug) => dex.species.get(slug);

const MONS = [
  { tier: 'S', tera: null, name: 'Charizard-Mega-Y', slug: 'charizard-megay', nickname: 'Blaze' },
  { tier: 'A', tera: null, name: 'Keldeo', slug: 'keldeo', nickname: 'Sword' },
  { tier: 'B', tera: null, name: 'Corsola-G', slug: 'corsola-galar', nickname: null },
  { tier: 'C', tera: 'Flying', name: 'Aerodactyl', slug: 'aerodactyl', nickname: 'Ptera' },
];
const KELDEO_MOVES = { keldeoresolute: 'Secret Sword' };

// ── the library ─────────────────────────────────────────────────────────────

test('each nicknamed pick is keyed by every species id it unlocks in the picker', () => {
  const map = rosterNicknames(MONS, getSpecies, KELDEO_MOVES);
  assert.deepStrictEqual(map, { charizardmegay: 'Blaze', keldeo: 'Sword', keldeoresolute: 'Sword', aerodactyl: 'Ptera' });
});

test('a just-added mon takes its nickname, whatever spelling the builder used', () => {
  const map = rosterNicknames(MONS, getSpecies, KELDEO_MOVES);
  for (const [species, nickname] of [['Charizard-Mega-Y', 'Blaze'], ['keldeoresolute', 'Sword'], ['Aerodactyl', 'Ptera']]) {
    const set = { species, name: '' };
    assert.strictEqual(applyNickname(set, map), true, species);
    assert.strictEqual(set.name, nickname);
  }
});

test('a name the coach typed, an unnamed pick and an undrafted mon are left alone', () => {
  const map = rosterNicknames(MONS, getSpecies, KELDEO_MOVES);
  const typed = { species: 'Aerodactyl', name: 'Rocky' };
  const unnamed = { species: 'Corsola-Galar', name: '' };
  const undrafted = { species: 'Pikachu', name: '' };
  for (const set of [typed, unnamed, undrafted]) assert.strictEqual(applyNickname(set, map), false);
  assert.deepStrictEqual([typed.name, unnamed.name, undrafted.name], ['Rocky', '', '']);
  assert.strictEqual(applyNickname({ species: 'Aerodactyl', name: '' }, null), false);
});

test('the packed team delimiters never reach the set name', () => {
  const set = { species: 'Aerodactyl', name: '' };
  assert.strictEqual(applyNickname(set, { aerodactyl: 'Pte|ra]' }), true);
  assert.strictEqual(set.name, 'Ptera');
  const blank = { species: 'Aerodactyl', name: '' };
  assert.strictEqual(applyNickname(blank, { aerodactyl: '|]' }), false);
  assert.strictEqual(blank.name, '');
});

const ROW = '<li class="result"><a data-entry="pokemon|Charizard-Mega-Y"><span class="col numcol">S</span> ' +
  '<span class="col pokemonnamecol">Cha<b>riz</b>ard<small>-Mega-Y</small></span> <span class="col typecol"></span></a></li>';

test('a nicknamed search row shows the nickname over the italic species, match bolding kept', () => {
  assert.strictEqual(nicknameSearchRow(ROW, 'Blaze'),
    '<li class="result"><a data-entry="pokemon|Charizard-Mega-Y"><span class="col numcol">S</span> ' +
    '<span class="col pokemonnamecol zst-nickcol"><span class="zst-nick">Blaze</span>' +
    '<span class="zst-nickreal">Cha<b>riz</b>ard<small>-Mega-Y</small></span></span> <span class="col typecol"></span></a></li>');
});

test('a search row without a nickname or a name column is unchanged, and markup is escaped', () => {
  assert.strictEqual(nicknameSearchRow(ROW, undefined), ROW);
  assert.strictEqual(nicknameSearchRow('<li class="result">Unrecognized pokemon</li>', 'Blaze'), '<li class="result">Unrecognized pokemon</li>');
  assert.ok(nicknameSearchRow(ROW, '<i>"&').includes('<span class="zst-nick">&lt;i&gt;&quot;&amp;</span>'));
});

// ── the injected script ─────────────────────────────────────────────────────
// ROSTER_RESTRICT as serve-client.js splices it into the client, run in a vm against
// a stand-in TeambuilderRoom whose setPokemon blanks the name like the real one.

const SERVE_CLIENT = fs.readFileSync(path.join(__dirname, '..', 'scripts', 'serve-client.js'), 'utf8');

function injectedRosterScript() {
  const head = 'const ROSTER_RESTRICT = `';
  const start = SERVE_CLIENT.indexOf(head);
  assert.ok(start > 0, 'serve-client.js still defines ROSTER_RESTRICT');
  const end = SERVE_CLIENT.indexOf('</script>`;', start);
  const ids = vm.runInNewContext(SERVE_CLIENT.match(/const FORMAT_ALLOW = (\[[^\]]*\]);/)[1]);
  return SERVE_CLIENT.slice(start + head.length, end)
    .replace('${ROSTER_LIB}', fs.readFileSync(path.join(__dirname, '..', 'lib', 'roster-teambuilder.js'), 'utf8'))
    .replace('${JSON.stringify(REQUIRED_MOVES)}', JSON.stringify(KELDEO_MOVES))
    .replace('${FORMAT_ALLOW_SET}', JSON.stringify(Object.fromEntries(ids.map((id) => [id, 1]))))
    .replace(/<\/?script>/g, '');
}

function makeRoomClass() {
  function TeambuilderRoom() {}
  TeambuilderRoom.prototype.setPokemon = function (species) {
    if (this.curSet.species === species) return;
    this.curSet.name = '';
    this.curSet.species = species;
  };
  TeambuilderRoom.prototype.save = function () { this.saves++; };
  TeambuilderRoom.prototype.updateSetTop = function () { this.redraws++; };
  return TeambuilderRoom;
}

function makeSearchClass() {
  function Search() {}
  Search.prototype.setType = function (type, format) { this.engine = { typedSearch: { format: format.slice(-10) } }; };
  Search.prototype.renderPokemonRow = function (pokemon) {
    return '<li class="result"><span class="col pokemonnamecol">' + pokemon.name + '</span> </li>';
  };
  return Search;
}

async function boot(mons) {
  let tick = () => {};
  const sandbox = {
    TeambuilderRoom: makeRoomClass(),
    BattleSearch: makeSearchClass(),
    DexSearch: function () {},
    Dex: { species: { get: getSpecies } },
    __zstName: 'coach',
    localStorage: { getItem: () => null },
    fetch: (url) => Promise.resolve({ json: () => Promise.resolve(url.startsWith('/zst-roster') ? { found: true, mons } : { mons }) }),
    setInterval: (fn) => { tick = fn; return 0; },
    clearInterval: () => {},
    setTimeout: () => 0,
    console: { log() {} },
  };
  sandbox.DexSearch.prototype.find = function () { return true; };
  sandbox.window = sandbox;
  vm.createContext(sandbox);
  vm.runInContext(injectedRosterScript(), sandbox);
  tick();
  for (let i = 0; i < 4; i++) await null;
  tick();
  return sandbox;
}

function room(sandbox, format, set) {
  const r = new sandbox.TeambuilderRoom();
  r.curTeam = { format };
  r.curSet = set || { species: '', name: '' };
  r.saves = r.redraws = 0;
  return r;
}

test('adding a nicknamed pick to a league team names it, redraws and saves', async () => {
  const sandbox = await boot(MONS);
  const r = room(sandbox, LEAGUE_FORMAT);
  r.setPokemon('Charizard-Mega-Y');
  assert.strictEqual(r.curSet.name, 'Blaze');
  assert.ok(r.redraws > 0 && r.saves > 0);
});

test('the nickname follows a species change and never overwrites a typed name', async () => {
  const sandbox = await boot(MONS);
  const r = room(sandbox, LEAGUE_FORMAT, { species: 'Aerodactyl', name: 'Rocky' });
  r.setPokemon('Aerodactyl');
  assert.strictEqual(r.curSet.name, 'Rocky', 'same species: setPokemon keeps the typed name');
  r.setPokemon('Keldeo');
  assert.strictEqual(r.curSet.name, 'Sword');
  r.setPokemon('Corsola-Galar');
  assert.strictEqual(r.curSet.name, '', 'a pick with no nickname stays unnamed');
});

test('a team in another format keeps the stock behaviour', async () => {
  const sandbox = await boot(MONS);
  const r = room(sandbox, OTHER_FORMAT);
  r.setPokemon('Charizard-Mega-Y');
  assert.strictEqual(r.curSet.name, '');
  assert.strictEqual(r.saves, 0);
});

function searchRow(sandbox, format, name) {
  const search = new sandbox.BattleSearch();
  search.setType('pokemon', format);
  return search.renderPokemonRow({ name });
}

test('the Pokemon search list names a nicknamed pick in league formats only', async () => {
  const sandbox = await boot(MONS);
  assert.ok(searchRow(sandbox, LEAGUE_FORMAT, 'Keldeo-Resolute').includes('<span class="zst-nick">Sword</span><span class="zst-nickreal">Keldeo-Resolute</span>'));
  assert.ok(!searchRow(sandbox, LEAGUE_FORMAT, 'Corsola-Galar').includes('zst-nick'));
  assert.ok(!searchRow(sandbox, OTHER_FORMAT, 'Keldeo').includes('zst-nick'));
});
