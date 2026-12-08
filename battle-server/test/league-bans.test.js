'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const { Dex, TeamValidator } = require('../lib/engine').requireEngine();
const { explicitRuleTable, applyLeagueBans } = require('../showdown-config/custom-formats');
const { buildCatalog } = require('../lib/league-bans');
const { stubLeague, withEnv } = require('./league-stub');

const SEASON_FORMAT = '[Gen 9 Champions] NatDex ZST Season 4';
const SIM_FORMAT = '[Gen 9 Champions] NatDex ZST Sim';
const LEAGUE_SOURCE = /banned by League bans/;
const NO_BANS = { banned: { moves: [], items: [] }, unbanned: { moves: [], items: [] } };

let cachedCatalog = null;
const catalog = () => cachedCatalog || (cachedCatalog = buildCatalog(SEASON_FORMAT));
const entry = (kind, id) => catalog()[kind].find((e) => e.id === id);

const smeargle = (o) => Object.assign({
  name: 'Smeargle', species: 'Smeargle', item: '', ability: 'Own Tempo', moves: ['Tackle'], nature: 'Hardy', evs: {}, ivs: {}, level: 50,
}, o);

function problemsWith(bans, set) {
  const validator = TeamValidator.get(SIM_FORMAT);
  validator.ruleTable = applyLeagueBans(validator.ruleTable, validator.dex, Object.assign({}, NO_BANS, bans));
  return validator.validateSet(set, {}) || [];
}

const mentions = (problems, name) => problems.filter((p) => p.includes(name));

test('the catalog marks what the format already bans', () => {
  for (const id of ['swagger', 'revivalblessing', 'hiddenpower', 'zippyzap', 'doubleteam', 'fissure', 'sheercold'])
    assert.strictEqual(entry('moves', id)?.banned, true, id);
  for (const id of ['firegem', 'rustedshield', 'brightpowder', 'laxincense', 'normaliumz', 'firiumz'])
    assert.strictEqual(entry('items', id)?.banned, true, id);
  for (const id of ['thunderbolt', 'protect', 'fakeout'])
    assert.strictEqual(entry('moves', id)?.banned, false, id);
  for (const id of ['normalgem', 'belueberry', 'leftovers', 'choicescarf'])
    assert.strictEqual(entry('items', id)?.banned, false, id);
});

test('the catalog leaves out variants, Z and Max moves and what the format has no way to allow', () => {
  for (const id of ['hiddenpowerfire', 'breakneckblitz', 'maxstrike', 'gmaxwildfire', 'baddybad'])
    assert.strictEqual(entry('moves', id), undefined, id);
  for (const id of ['baxcalibrite', 'crucibellite'])
    assert.strictEqual(entry('items', id), undefined, id);
});

test('the catalog lists each kind once, sorted by name', () => {
  for (const kind of ['moves', 'items']) {
    const names = catalog()[kind].map((e) => e.name);
    assert.deepStrictEqual(names, [...names].sort(), kind);
    assert.strictEqual(new Set(catalog()[kind].map((e) => e.id)).size, names.length, kind);
  }
});

test('explicitRuleTable turns the OHKO and Z-Move clauses into bans without touching the format', () => {
  const format = Dex.formats.get(SEASON_FORMAT);
  const original = Dex.formats.getRuleTable(format);
  const explicit = explicitRuleTable(original, Dex.forFormat(format));
  assert.notStrictEqual(explicit, original);
  assert.ok(!explicit.has('ohkoclause'));
  assert.ok(!explicit.has('zmoveclause'));
  assert.ok(explicit.has('-move:fissure'));
  assert.ok(explicit.has('-item:normaliumz'));
  assert.ok(original.has('ohkoclause'));
  assert.ok(!original.has('-move:fissure'));
});

test('a league ban rejects a move and an item the format allows', () => {
  const problems = problemsWith({ banned: { moves: ['thunderbolt'], items: ['leftovers'] } },
    smeargle({ item: 'Leftovers', moves: ['Thunderbolt'] }));
  assert.match(mentions(problems, 'Thunderbolt').join(), LEAGUE_SOURCE);
  assert.match(mentions(problems, 'Leftovers').join(), LEAGUE_SOURCE);
});

test('a league ban overrides the format\'s own unban', () => {
  const problems = problemsWith({ banned: { moves: [], items: ['belueberry'] } }, smeargle({ item: 'Belue Berry' }));
  assert.match(mentions(problems, 'Belue Berry').join(), LEAGUE_SOURCE);
});

test('unbanning lifts banlist and clause bans one entry at a time', () => {
  const unbanned = { moves: ['swagger', 'fissure'], items: ['normaliumz', 'firegem'] };
  assert.deepStrictEqual(mentions(problemsWith({ unbanned }, smeargle({ moves: ['Swagger', 'Fissure'] })), 'Swagger'), []);
  assert.deepStrictEqual(mentions(problemsWith({ unbanned }, smeargle({ moves: ['Fissure'] })), 'Fissure'), []);
  assert.deepStrictEqual(mentions(problemsWith({ unbanned }, smeargle({ item: 'Normalium Z' })), 'Normalium Z'), []);
  assert.deepStrictEqual(mentions(problemsWith({ unbanned }, smeargle({ item: 'Fire Gem' })), 'Fire Gem'), []);
  assert.notDeepStrictEqual(mentions(problemsWith({ unbanned }, smeargle({ moves: ['Sheer Cold'] })), 'Sheer Cold'), []);
  assert.notDeepStrictEqual(mentions(problemsWith({ unbanned }, smeargle({ item: 'Firium Z' })), 'Firium Z'), []);
});

test('with no league changes the overlay keeps every default', () => {
  assert.notDeepStrictEqual(mentions(problemsWith({}, smeargle({ moves: ['Swagger'] })), 'Swagger'), []);
  assert.notDeepStrictEqual(mentions(problemsWith({}, smeargle({ moves: ['Fissure'] })), 'Fissure'), []);
  assert.notDeepStrictEqual(mentions(problemsWith({}, smeargle({ item: 'Normalium Z' })), 'Normalium Z'), []);
  assert.deepStrictEqual(mentions(problemsWith({}, smeargle({ moves: ['Thunderbolt'] })), 'Thunderbolt'), []);
});

test('an overlay never leaks into the next validation', () => {
  problemsWith({ banned: { moves: ['thunderbolt'], items: [] }, unbanned: { moves: ['swagger'], items: [] } }, smeargle());
  const fresh = TeamValidator.get(SIM_FORMAT).validateSet(smeargle({ moves: ['Thunderbolt', 'Swagger'] }), {}) || [];
  assert.deepStrictEqual(mentions(fresh, 'Thunderbolt'), []);
  assert.notDeepStrictEqual(mentions(fresh, 'Swagger'), []);
});

const seasonProblems = () =>
  TeamValidator.get(SEASON_FORMAT).validateTeam([smeargle({ moves: ['Thunderbolt', 'Swagger'] })], { user: 'coach' }) || [];

test('ZST Season 4 enforces the league\'s bans from the site', async () => {
  const bans = { banned: { moves: ['thunderbolt'], items: [] }, unbanned: { moves: ['swagger'], items: [] } };
  const roster = { found: true, mons: [{ slug: 'smeargle', tier: 'C', tera: 'Normal' }] };
  const site = await stubLeague({ '/bans': bans, '/roster/coach': roster });
  try {
    const problems = withEnv({
      DRAFT_BANS_URL: `http://127.0.0.1:${site.port}/bans`,
      DRAFT_ROSTER_URL: `http://127.0.0.1:${site.port}/roster`,
    }, seasonProblems);
    assert.match(mentions(problems, 'Thunderbolt').join(), LEAGUE_SOURCE);
    assert.deepStrictEqual(mentions(problems, 'Swagger'), []);
  }
  finally { site.stop(); }
});

test('ZST Season 4 refuses a team when the league\'s bans cannot be read', () => {
  const problems = withEnv({
    DRAFT_BANS_URL: 'http://127.0.0.1:1/bans',
    DRAFT_ROSTER_URL: 'http://127.0.0.1:1/roster',
  }, seasonProblems);
  assert.ok(problems.some((p) => /league's bans/.test(p)), problems.join(' | '));
});
