'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const { spawnSync } = require('node:child_process');
const path = require('node:path');
const { stubLeague, withEnv } = require('./league-stub');
// The same engine lib/random-team.js uses: RESTRICTION_FORMAT is a champions-mod
// format, which the npm package's dex has never heard of.
const { Teams, Dex, TeamValidator, toID } = require('../lib/engine').requireEngine();
const { buildRandomTeam, buildTeamWithTera, randomSet, movePool, learnsetFor, legalizeSet, LEGALIZE_ROUNDS,
  validateTeam, validatorForSets, RESTRICTIONS, RESTRICTION_FORMAT } = require('../lib/random-team');

// randomSet builds the fully-random-but-legal sets the demo/sim teams are made of.
// The load-bearing rule these guard: a MEGA is fielded as its BASE form holding
// the mega stone (it mega-evolves in battle), never the mega forme with no item.

test('a mega slug becomes the BASE species holding its mega stone', () => {
  const set = randomSet('charizard-megay');
  assert.equal(set.species, 'Charizard', 'fields the base form, not Charizard-Mega-Y');
  assert.equal(set.item, 'Charizardite Y', 'holds the mega stone');
  // Its ability + moves must be legal for the BASE form (what it has until it megas).
  const base = Dex.species.get('Charizard');
  assert.ok(Object.values(base.abilities).includes(set.ability), 'base-form ability');
});

test('every known official mega maps base + its own stone', () => {
  for (const [slug, base, stone] of [
    ['venusaur-mega', 'Venusaur', 'Venusaurite'],
    ['blastoise-mega', 'Blastoise', 'Blastoisinite'],
    ['gardevoir-mega', 'Gardevoir', 'Gardevoirite'],
    ['charizardmegax', 'Charizard', 'Charizardite X'],
  ]) {
    const set = randomSet(slug);
    assert.equal(set.species, base, `${slug} -> ${base}`);
    assert.equal(set.item, stone, `${slug} holds ${stone}`);
  }
});

test('a non-mega keeps its own species and gets a held item', () => {
  const set = randomSet('garchomp');
  assert.equal(set.species, 'Garchomp');
  assert.ok(set.item && set.item.length > 0, 'a non-mega carries a random item');
});

test('sets carry a random-but-legal nature, Stat Point spread, and IV spread', () => {
  const stats = ['hp', 'atk', 'def', 'spa', 'spd', 'spe'];
  const natureNames = new Set(Dex.natures.all().map((n) => n.name));
  const seenNatures = new Set();
  // Sample many sets so the legality checks and the "not all Hardy" variety claims are
  // exercised across the random space, not one lucky draw. Champions replaced EVs with
  // Stat Points: 66 per mon, at most 32 in a stat, and no 4-point granularity.
  for (let i = 0; i < 300; i++) {
    const set = randomSet('garchomp');
    assert.ok(natureNames.has(set.nature), `nature ${set.nature} is a real nature`);
    seenNatures.add(set.nature);
    assert.equal(set.level, 50, 'Champions battles are level 50');

    let total = 0;
    for (const s of stats) {
      const ev = set.evs[s];
      assert.ok(Number.isInteger(ev) && ev >= 0 && ev <= 32, `Stat Points ${s}=${ev} in 0..32`);
      total += ev;
      const iv = set.ivs[s];
      assert.ok(Number.isInteger(iv) && iv >= 0 && iv <= 31, `IV ${s}=${iv} in 0..31`);
    }
    assert.ok(total <= 66, `Stat Point total ${total} <= 66`);
  }
  // Randomness actually varies the nature (not pinned to one value).
  assert.ok(seenNatures.size > 5, `saw ${seenNatures.size} distinct natures over 300 sets`);
});

// ── Tera type: only C-tier mons carry one (from the draft), and the runner teras
// exactly those, ASAP. The set + team-build side of that is guarded here; the AI
// side is guarded by the battle integration test.

test('a Tera type is baked onto the set only when given one (C-tier mons)', () => {
  assert.equal(randomSet({ s: 'garchomp', t: 'Steel' }).teraType, 'Steel', 'C-tier: teras to its drafted type');
  assert.equal(randomSet({ s: 'garchomp', t: null }).teraType, undefined, 'non-C: no Tera type');
  assert.equal(randomSet('garchomp').teraType, undefined, 'a bare slug is treated as non-C');
});

test('buildTeamWithTera reports exactly the mons that carry a Tera type', () => {
  const { team, teraNames } = buildTeamWithTera(
    [{ s: 'pikachu', t: 'Water' }, { s: 'garchomp', t: null }, { s: 'snorlax', t: 'Fairy' }], 6);
  assert.deepEqual([...teraNames].sort(), ['Pikachu', 'Snorlax'], 'the two tera-typed mons, not Garchomp');
  const packed = Teams.unpack(team);
  assert.equal(packed.find((m) => m.species === 'Pikachu').teraType, 'Water');
  assert.equal(packed.find((m) => m.species === 'Garchomp').teraType || '', '');
});

test('in a real battle, the C-tier mon teras to its type and non-C mons never do', () => {
  // Home leads a C-tier Pikachu (Water) alongside a non-C Garchomp; the away side
  // is all non-C. Pikachu is active from turn 1, so it teras that turn.
  const spec = { matches: [{
    homeName: 'H', awayName: 'A',
    homeTeam: [{ s: 'pikachu', t: 'Water' }, { s: 'garchomp', t: null }],
    awayTeam: [{ s: 'snorlax', t: null }, { s: 'skarmory', t: null }],
  }] };
  const script = path.join(__dirname, '..', 'scripts', 'simulate-season.js');
  const res = spawnSync('node', [script], { input: JSON.stringify(spec), encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  assert.equal(res.status, 0, res.stderr);

  const teras = JSON.parse(res.stdout)[0].log.split('\n').filter((l) => l.startsWith('|-terastallize|'));
  assert.ok(teras.some((l) => /Pikachu\|Water/.test(l)), `C-tier Pikachu should tera to Water; got ${JSON.stringify(teras)}`);
  assert.ok(!teras.some((l) => l.includes('p2')), 'the all-non-C away side never teras');
  assert.ok(!teras.some((l) => l.includes('Garchomp')), 'the non-C Garchomp never teras');
}, { timeout: 60000 });

test('a stone-less mega (Mega Rayquaza) stays the forme with no item', () => {
  // Rayquaza megas via a move (Dragon Ascent), not a stone, there is no stone to
  // hold, so it can only be fielded as the forme itself, itemless.
  const set = randomSet('rayquaza-mega');
  assert.equal(set.species, 'Rayquaza-Mega');
  assert.equal(set.item, '');
});

test('the packed mega team round-trips to base species holding the stone', () => {
  const packed = buildRandomTeam(['charizard-megay'], 1);
  const [mon] = Teams.unpack(packed);
  assert.equal(mon.species, 'Charizard');
  assert.equal(mon.item, 'Charizardite Y');
});

test('a mega is LED (packed first) so it reliably comes in to mega-evolve', () => {
  // Team preview brings the packed team "default" (the first slots are the leads),
  // and the sim AI only mega-evolves a mon that is ACTUALLY on the field. A mega
  // stuck in the back that the random AI never switches in just sits there as its
  // un-evolved base form (the "Floette that never becomes Mega Floette" bug). So a
  // mega placed anywhere in the roster must be floated to the front.
  const team = Teams.unpack(buildRandomTeam(['garchomp', 'snorlax', 'gyarados-mega', 'gengar'], 4));
  assert.equal(team[0].species, 'Gyarados', 'the mega (as its base form) leads');
  assert.ok(Dex.items.get(team[0].item).megaStone, 'and it holds its mega stone');
  // The other three keep their spots behind it (order among them is the sample's).
  assert.deepEqual(team.slice(1).map((m) => m.species).sort(), ['Garchomp', 'Gengar', 'Snorlax']);
});

// ── format restrictions applied at team-build time (the sim battles under
// custom-game, which bans nothing, so we strip these here, the same options the
// Showdown team builder would refuse to submit) ─────────────────────────────────

test('the restriction set covers evasion, OHKO, evasion items and abilities', () => {
  for (const id of ['doubleteam', 'minimize', 'fissure', 'guillotine', 'horndrill', 'sheercold', 'swagger'])
    assert.ok(RESTRICTIONS.moves.has(id), `expected ${id} to be restricted`);
  assert.ok(RESTRICTIONS.items.has('brightpowder'), 'Bright Powder should be restricted');
  assert.ok(RESTRICTIONS.abilities.has('sandveil'), 'Sand Veil should be restricted');
});

test('movePool strips a restricted move a species would otherwise learn', () => {
  // Find a real species whose raw learnset includes Double Team (an old TM move),
  // and confirm movePool drops it, proving the filter isn't vacuous.
  let found = null;
  for (const sp of Dex.species.all()) {
    const ls = Dex.data.Learnsets[sp.id];
    if (ls && ls.learnset && ls.learnset.doubleteam) { found = sp; break; }
  }
  assert.ok(found, 'expected some species to learn Double Team');
  assert.ok(!movePool(found).includes('doubleteam'), `${found.name}'s movePool still had Double Team`);
});

test('generated sets never carry a restricted move, item or ability', () => {
  const roster = ['garchomp', 'dragonite', 'clefable', 'snorlax', 'gengar', 'togekiss',
    'porygon2', 'tyranitar', 'gyarados', 'blissey'];
  for (let i = 0; i < 20; i++) { // sweep, since sets are random
    for (const set of Teams.unpack(buildRandomTeam(roster, 6))) {
      for (const m of set.moves) assert.ok(!RESTRICTIONS.moves.has(toID(m)), `restricted move ${m}`);
      if (set.item) assert.ok(!RESTRICTIONS.items.has(toID(set.item)), `restricted item ${set.item}`);
      assert.ok(!RESTRICTIONS.abilities.has(toID(set.ability)), `restricted ability ${set.ability}`);
    }
  }
});

const NO_LEAGUE_BANS = { banned: { moves: [], items: [] }, unbanned: { moves: [], items: [] } };

test('Showdown refuses to submit a team that carries an evasion move', async () => {
  // The strong guarantee: the format's own validator (what the team builder runs
  // on submit) rejects an evasion move, so it can never reach a battle.
  const validator = new TeamValidator(RESTRICTION_FORMAT);
  const set = randomSet('garchomp');
  const bad = { ...set, moves: ['earthquake', 'doubleteam', 'dragonclaw', 'protect'] };
  const site = await stubLeague({ '/bans': NO_LEAGUE_BANS });
  let errors;
  try { errors = withEnv({ DRAFT_BANS_URL: `http://127.0.0.1:${site.port}/bans` }, () => validator.validateTeam([bad])); }
  finally { site.stop(); }
  assert.ok(errors && errors.some((e) => /evasion|double\s*team/i.test(e)),
    `expected an evasion rejection, got: ${errors}`);
});

test('a generated set passes the format\'s evasion / OHKO / swagger clauses', () => {
  // Our built teams carry none of the restricted options, so a validator running
  // exactly those clauses accepts them (no evasion/OHKO/swagger complaint).
  // -Swagger, not 'Swagger Clause': the engine dropped that rule, so the league format
  // bans the move directly (see showdown-config/custom-formats.js).
  const validator = new TeamValidator('gen9doublescustomgame@@@Evasion Clause, OHKO Clause, -Swagger');
  const team = ['garchomp', 'dragonite', 'tyranitar'].map(randomSet);
  const errors = validator.validateTeam(team) || [];
  assert.ok(!errors.some((e) => /evasion|OHKO|swagger/i.test(e)), `unexpected clause error: ${errors}`);
});

// ── Nat Dex Doubles legality gate: generated sets are validated with Showdown's own
// TeamValidator (the Validate button's engine) and repaired until legal, so the sim
// battles legal teams. See lib/random-team.js "Legality gate". ───────────────────

test('movePool does not borrow a regional forme its base forme\'s moves', () => {
  // The bug this guards: Arcanine-Hisui used to inherit Kanto Arcanine's learnset and
  // "learn" Dragon Breath (which the Hisuian forme can't), an illegal move Nat Dex
  // validation rejects. Its OWN learnset must be used; the base's must NOT leak in.
  assert.ok(movePool(Dex.species.get('arcanine')).includes('dragonbreath'),
    'Kanto Arcanine really does learn Dragon Breath (guard is not vacuous)');
  assert.ok(!movePool(Dex.species.get('arcanine-hisui')).includes('dragonbreath'),
    'Arcanine-Hisui must NOT inherit its base forme\'s Dragon Breath');
});

test('legalizeSet repairs an illegal set until the validator accepts it', () => {
  // Celebrate + Dragon Breath are incompatible, Zap Cannon needs perfect IVs; a mash
  // of them fails validation. legalizeSet bans the unlearnable move, maxes IVs and
  // resamples until the set is legal.
  const bad = randomSet('gyarados');
  bad.moves = ['dragonbreath', 'celebrate', 'zapcannon', 'splash'];
  for (const s of ['hp', 'atk', 'def', 'spa', 'spd', 'spe']) bad.ivs[s] = 0;
  const validator = validatorForSets([bad]);
  assert.ok((validator.validateSet(bad, {}) || []).length, 'starts illegal');
  assert.ok(legalizeSet(bad, validator), 'legalizeSet reports success');
  assert.equal((validator.validateSet(bad, {}) || []).length, 0, 'and the set now validates');
});

test('legalizeSet repairs the same way twice under the same rng', () => {
  // The draw is injectable so a seeded headless run (DraftBot --seed) replays a repair
  // exactly; Math.random stays the default for everyone else.
  const lcg = (seed) => () => (seed = (seed * 1664525 + 1013904223) >>> 0) / 0x100000000;
  const repaired = [];
  for (let i = 0; i < 2; i++) {
    const bad = randomSet('gyarados');
    bad.moves = ['dragonbreath', 'celebrate', 'zapcannon', 'splash'];
    for (const s of ['hp', 'atk', 'def', 'spa', 'spd', 'spe']) bad.ivs[s] = 0;
    assert.ok(legalizeSet(bad, validatorForSets([bad]), LEGALIZE_ROUNDS, lcg(7)), 'repair ' + i + ' succeeds');
    repaired.push(bad.moves.slice());
  }
  assert.deepEqual(repaired[0], repaired[1], 'same rng, same moves');
});

test('every generated team passes Nat Dex Doubles validation', () => {
  // Includes the awkward cases: official + custom megas (base + stone), regional formes
  // whose old learnset crossing produced illegal moves, and Floette-Eternal, an
  // unreleased mon Standard NatDex bans as a species but the DRAFT allows (unbanned
  // per roster, so its build is still checked for legal moves/IVs).
  const roster = ['charizard-megay', 'malamar-mega', 'floette-eternal', 'arcanine-hisui',
    'zapdos-galar', 'ursaluna-bloodmoon', 'tauros-paldeablaze', 'perrserker', 'azumarill',
    'baxcalibur', 'garchomp', 'annihilape'];
  for (let i = 0; i < 15; i++) { // sweep, sets are random
    const problems = validateTeam(buildRandomTeam(roster, 6));
    assert.deepEqual(problems, [], `team ${i} had validation problems: ${problems.join(' | ')}`);
  }
});

test('buildRandomTeam samples `count` from a larger roster and skips unknowns', () => {
  const roster = ['garchomp', 'dragonite', 'not-a-real-pokemon', 'greninja', 'kingambit', 'corviknight', 'toxapex'];
  const packed = buildRandomTeam(roster, 6);
  const team = Teams.unpack(packed);
  assert.equal(team.length, 6, 'brings exactly 6');
  assert.ok(team.every((s) => Dex.species.get(s.species).exists), 'no unknown species slip in');
});

// ── the league's custom "megas" (ChampionsRegMA content) ─────────────────────
// They aren't in a vanilla pokemon-showdown; scripts/showdown.js merges them into
// the bundled engine as PLAIN gen-9 mega data (species + string-format stones +
// a formats-data row, see showdown-config/custom-megas.js) so the stock engine's
// own canMegaEvo evolves them with no sim/ruleset/format changes. The data file is
// checked unconditionally; the behaviour tests need the merge (which the running
// battle server does) and SKIP on a fresh checkout rather than failing.

const CUSTOM_MEGAS = require('../showdown-config/custom-megas.js');

test('custom-megas.js is well-formed: string-format stones mapping base <-> a listed mega', () => {
  const { Pokedex, Items } = CUSTOM_MEGAS;
  assert.ok(Object.keys(Pokedex).length >= 40, `expected a full set, got ${Object.keys(Pokedex).length}`);
  const megaNames = new Set(Object.values(Pokedex).map((s) => s.name));
  const stoneNames = new Set(Object.values(Items).map((i) => i.name));
  for (const [id, item] of Object.entries(Items)) {
    // Plain strings are what the STOCK canMegaEvo reads (not the cache's object form).
    assert.equal(typeof item.megaStone, 'string', `${id}.megaStone is a string`);
    assert.equal(typeof item.megaEvolves, 'string', `${id}.megaEvolves is a string`);
    assert.ok(megaNames.has(item.megaStone), `${id} evolves into a listed species (${item.megaStone})`);
  }
  for (const sp of Object.values(Pokedex)) {
    assert.equal(sp.forme && sp.forme.startsWith('Mega'), true, `${sp.name} is a Mega forme`);
    assert.ok(stoneNames.has(sp.requiredItem), `${sp.name} needs a listed stone (${sp.requiredItem})`);
    // A formats-data row must exist, or Mix and Mega's init crashes writing to it.
    assert.ok(CUSTOM_MEGAS.FormatsData[Dex.toID(sp.name)], `${sp.name} has a formats-data row`);
  }
});

const MEGA_ENGINE = Dex.species.get('malamarmega').exists
  ? false
  : 'engine has no Malamar-Mega: build the client once (it produces the champions engine), or start the battle server so the custom megas get merged';

test('a league mega is a real mega species its stone evolves', { skip: MEGA_ENGINE }, () => {
  const sp = Dex.species.get('malamarmega');
  assert.ok(sp.isMega, 'Malamar-Mega is a mega');
  assert.equal(sp.baseSpecies, 'Malamar');
  const stone = Dex.items.get(sp.requiredItem);
  // Two shapes: the champions engine maps {baseSpecies: megaForme}, and the older
  // engine (with showdown-config/custom-megas.js merged in) names the mega directly.
  assert.deepEqual(
    typeof stone.megaStone === 'string' ? stone.megaStone : stone.megaStone['Malamar'],
    'Malamar-Mega'
  );
});

test('a custom mega slug is fielded as its BASE form holding its stone', { skip: MEGA_ENGINE }, () => {
  const set = randomSet('malamar-mega');
  assert.equal(set.species, 'Malamar', 'base form, not Malamar-Mega');
  assert.equal(set.item, 'Malamarite', 'holds its stone');
});

test('a roster of custom megas fields a full team (drafted megas no longer vanish)', { skip: MEGA_ENGINE }, () => {
  // The reported bug: a 9-mon roster with FOUR custom megas fielded only its 5
  // non-mega mons, because the engine didn't know the megas and dropped them.
  const roster = ['froslass-mega', 'masquerain', 'scrafty-mega', 'staraptor-mega',
    'mandibuzz', 'volbeat', 'yanmega', 'tauros-paldeaaqua', 'falinks-mega'];
  assert.equal(roster.filter((s) => Dex.species.get(s).exists).length, roster.length, 'all nine are known');
  assert.equal(Teams.unpack(buildRandomTeam(roster, 6)).length, 6, 'brings a full 6, not 5');
});

test('every format still builds with the custom megas merged (Mix and Mega guard)', { skip: MEGA_ENGINE }, () => {
  // Adding mega stones used to crash Mix and Mega\'s init (it writes isNonstandard
  // to each stone\'s formats-data row); the merged formats-data rows prevent that,
  // so every format\'s rule table still builds (no server-connect crash).
  Dex.includeFormats();
  for (const f of Dex.formats.all()) {
    assert.doesNotThrow(() => Dex.formats.getRuleTable(f), `format ${f.id} should still build`);
  }
});

test('a custom mega mega-evolves in a sim battle, with C-tier tera alongside', { skip: MEGA_ENGINE, timeout: 60000 }, () => {
  // Home leads a custom-mega Malamar (holds its stone → megas turn 1) next to a
  // C-tier Pikachu (teras). One battle exercises both gimmicks: mega + tera.
  // megaImmediate makes the sim AI always mega the first turn it can (season sims
  // otherwise vary the timing / sometimes skip it), so one battle is deterministic.
  const spec = { megaImmediate: true, matches: [{
    homeName: 'H', awayName: 'A',
    homeTeam: [{ s: 'malamar-mega', t: null }, { s: 'pikachu', t: 'Water' }],
    awayTeam: [{ s: 'snorlax', t: null }, { s: 'skarmory', t: null }],
  }] };
  const script = path.join(__dirname, '..', 'scripts', 'simulate-season.js');
  const res = spawnSync('node', [script], { input: JSON.stringify(spec), encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  assert.equal(res.status, 0, res.stderr);
  const log = JSON.parse(res.stdout)[0].log;
  assert.ok(/\|-mega\|[^\n]*Malamar/.test(log), `custom Malamar should mega-evolve; log had no Malamar mega`);
  assert.ok(/\|-terastallize\|[^\n]*Pikachu\|Water/.test(log), 'C-tier Pikachu should still tera to Water');
});

// movePool: a forme with no prevo carries on to the forme it changes from, as Showdown's
// learnsetParent does, so a forme's own tiny learnset doesn't become its whole pool.

const poolOf = (name) => movePool(Dex.species.get(name));

test('Rotom-Frost keeps Blizzard and inherits Rotom\'s moves', () => {
  const frost = poolOf('Rotom-Frost');
  const base = poolOf('Rotom');
  assert.ok(frost.includes('blizzard'), 'Blizzard stays');
  for (const m of ['thunderbolt', 'shadowball', 'voltswitch'])
    assert.ok(base.includes(m) && frost.includes(m), `${m} is in Rotom-Frost's pool`);
  assert.ok(frost.length >= base.length, `${frost.length} >= ${base.length}`);
});

test('every Rotom appliance has its signature move plus Rotom\'s pool', () => {
  const base = poolOf('Rotom');
  for (const [name, move] of [
    ['Rotom-Heat', 'overheat'],
    ['Rotom-Wash', 'hydropump'],
    ['Rotom-Frost', 'blizzard'],
    ['Rotom-Fan', 'airslash'],
    ['Rotom-Mow', 'leafstorm'],
  ]) {
    const pool = poolOf(name);
    assert.ok(pool.includes(move), `${name} has ${move}`);
    for (const m of base) assert.ok(pool.includes(m), `${name} has Rotom's ${m}`);
  }
});

test('Necrozma-Dusk-Mane includes Necrozma\'s moves', () => {
  const pool = poolOf('Necrozma-Dusk-Mane');
  const base = poolOf('Necrozma');
  assert.ok(base.length > 1);
  for (const m of base) assert.ok(pool.includes(m), `Necrozma-Dusk-Mane has ${m}`);
});

test('inheriting from changesFrom does not widen Arcanine-Hisui or Kyurem-Black', () => {
  assert.ok(!poolOf('Arcanine-Hisui').includes('dragonbreath'), 'Arcanine-Hisui still cannot learn Dragon Breath');
  const own = learnsetFor(Dex.species.get('Kyurem-Black'));
  const kyuremOnly = Object.keys(learnsetFor(Dex.species.get('Kyurem')))
    .filter((m) => !(m in own) && poolOf('Kyurem').includes(m));
  assert.ok(kyuremOnly.length > 0, 'Kyurem has a move Kyurem-Black\'s own learnset lacks');
  const black = poolOf('Kyurem-Black');
  for (const m of kyuremOnly) assert.ok(!black.includes(m), `Kyurem-Black stays without Kyurem's ${m}`);
  for (const m of black) assert.ok(m in own, `${m} is in Kyurem-Black's own learnset`);
});

test('a Rotom-Frost set has four moves', () => {
  for (let i = 0; i < 20; i++)
    assert.equal(randomSet('rotomfrost').moves.length, 4);
});

// A mega evolves from whichever forme its stone names, which is not always the base
// species: Floette-Mega comes from Floette-Eternal, Meowstic-F-Mega from Meowstic-F.
const megaHolders = (dex) => dex.species.all()
  .filter((sp) => sp.isMega && sp.requiredItem)
  .map((sp) => ({ mega: sp, holder: typeof sp.battleOnly === 'string' ? sp.battleOnly : sp.baseSpecies }));

test('every stone mega is fielded as the forme its stone evolves', () => {
  const megas = megaHolders(Dex);
  for (const name of ['Floette-Mega', 'Meowstic-F-Mega', 'Tatsugiri-Droopy-Mega', 'Magearna-Original-Mega'])
    assert.ok(megas.some(({ mega }) => mega.name === name), `${name} is in the dex`);
  for (const { mega, holder } of megas) {
    const set = randomSet(mega.id);
    assert.equal(set.species, holder, `${mega.name} is fielded as ${holder}`);
    const stone = Dex.items.get(set.item).megaStone;
    const evolves = typeof stone === 'string' ? stone : stone[set.species] || Object.entries(stone)
      .filter(([key]) => [].concat(Dex.species.get(key).battleOnly || []).includes(set.species))
      .map(([, forme]) => forme)[0];
    assert.equal(evolves, mega.name, `${set.species} @ ${set.item} mega-evolves into ${mega.name}`);
  }
});
