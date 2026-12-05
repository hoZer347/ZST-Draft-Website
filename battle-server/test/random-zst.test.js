'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const { spawn } = require('node:child_process');
const http = require('node:http');
const path = require('node:path');
const { Dex, PRNG, TeamValidator, Teams, toID } = require('../lib/engine').requireEngine();
const { baseFormeId } = require('../showdown-config/custom-formats');
const { TIER_CAPS, TEAM_SIZE, SIDES, toStatPoints, originLabel, buildPool, generateTeams } = require('../showdown-config/random-zst-teams');

const FORMAT_ID = 'gen9championsnatdexrandomzst';
const VALIDATOR_FORMAT = 'gen9championsnatdexzstsim';
const SEED_COUNT = 40;
const LEVEL = 50;
const dex = Dex.mod('champions');

const PASTE_GOUGING = `He's here too ig (Gouging Fire) @ Booster Energy
Ability: Protosynthesis
Level: 50
Tera Type: Fire
EVs: 1 HP / 32 Atk / 1 SpD / 32 Spe
Adamant Nature
- Outrage
- Flare Blitz
- Dragon Dance
- Burning Bulwark

Working Wade (Walking Wake) @ Choice Specs
Ability: Protosynthesis
Level: 50
Tera Type: Water
EVs: 5 HP / 32 SpA / 29 Spe
Timid Nature
- Hydro Steam
- Draco Meteor
- Surf
- Flip Turn

Queam (Vanilluxe) @ Choice Scarf
Ability: Snow Warning
Level: 50
Tera Type: Ice
EVs: 11 HP / 32 SpA / 23 Spe
Modest Nature
- Blizzard
- Freeze-Dry
- Icy Wind
- Aurora Veil

Zapdos-Glue (Zapdos-Galar) @ Choice Band
Ability: Defiant
Level: 50
Tera Type: Fighting
EVs: 2 HP / 32 Atk / 32 Spe
Jolly Nature
- Close Combat
- Brave Bird
- Low Sweep
- U-turn

Somehow Viable (Impidimp) (M) @ Focus Sash
Ability: Prankster
Level: 50
Tera Type: Poison
EVs: 31 HP / 3 Atk / 32 SpD
Careful Nature
- Fake Out
- Fake Tears
- Parting Shot
- Light Screen
`;

const PASTE_DIALGA = `Dialga (Dialga-Origin) @ Adamant Crystal
Ability: Pressure
Level: 50
Tera Type: Steel
EVs: 28 HP / 32 Def / 6 SpA
Relaxed Nature
- Body Press
- Flash Cannon
- Power Gem
- Dragon Pulse

Clefairy @ Eviolite
Ability: Friend Guard
Level: 50
Tera Type: Fairy
EVs: 2 HP / 32 Def / 32 SpD
Bold Nature
- Heal Pulse
- Helping Hand
- Follow Me
- Baton Pass

Ursaluna @ Flame Orb
Ability: Guts
Level: 50
Tera Type: Ground
EVs: 32 HP / 32 Atk / 2 SpD
Brave Nature
- Headlong Rush
- Protect
- Ice Punch
- Facade

Moltres (Moltres-Galar) @ Sitrus Berry
Ability: Berserk
Level: 50
Tera Type: Dark
EVs: 32 HP / 32 SpA / 2 SpD
Modest Nature
- Tailwind
- Fiery Wrath
- Protect
- Taunt

Iron Hands @ Booster Energy
Ability: Quark Drive
Level: 50
Tera Type: Fighting
EVs: 32 Atk / 32 Def / 2 SpD
Adamant Nature
- Protect
- Heavy Slam
- Drain Punch
- Ice Punch

Milotic @ Leftovers
Ability: Competitive
Level: 50
Tera Type: Water
EVs: 32 HP / 2 Def / 32 SpA
Modest Nature
- Ice Beam
- Scald
- Life Dew
- Rain Dance
`;

const PASTE_MARSHADOW = `The Gooch (Marshadow) @ Expert Belt
Ability: Technician
Level: 50
Tera Type: Fighting
EVs: 2 HP / 32 Atk / 32 Spe
Jolly Nature
- Spectral Thief
- Fire Punch
- Brick Break
- Protect

Suck em off (Tornadus) (M) @ Yache Berry
Ability: Prankster
Level: 50
Tera Type: Flying
EVs: 19 HP / 32 SpA / 15 Spe
Modest Nature
- Tailwind
- Sludge Bomb
- Heat Wave
- Torment

Mouth em (Maushold) @ Choice Specs
Ability: Technician
Level: 50
Tera Type: Normal
EVs: 32 HP / 32 SpA / 2 Spe
Modest Nature
- Follow Me
- Helping Hand
- Switcheroo
- Mud Shot

Im gonna whack ya (Blaziken) @ Charcoal
Ability: Blaze
Level: 50
Tera Type: Fire
EVs: 2 HP / 32 Atk / 32 Spe
Adamant Nature
- Substitute
- Swords Dance
- Fire Punch
- Rock Slide

Give em the lips (Frosmoth) @ Life Orb
Ability: Ice Scales
Level: 50
Tera Type: Fairy
EVs: 22 HP / 32 SpA / 12 Spe
Modest Nature
- Quiver Dance
- Tera Blast
- Blizzard
- Aurora Veil

The Don (Gastrodon) @ Leftovers
Ability: Storm Drain
Level: 50
Tera Type: Water
EVs: 32 HP / 2 SpA / 32 SpD
Calm Nature
- Earth Power
- Ancient Power
- Recover
- Yawn
`;

const PASTE_STARAPTOR = `Celesteela @ Power Herb
Ability: Beast Boost
Level: 50
EVs: 32 HP / 20 SpA / 14 SpD
Modest Nature
- Meteor Beam
- Flash Cannon
- Wide Guard
- Protect

Staraptor-Mega @ Staraptite
Ability: Intimidate
Level: 50
EVs: 7 HP / 32 Atk / 27 Spe
Jolly Nature
- Close Combat
- Brave Bird
- Protect
- Tailwind

Birb (Staraptor) @ Choice Band
Ability: Intimidate
Level: 50
EVs: 2 HP / 32 Atk / 32 Spe
Jolly Nature
- Close Combat
- Brave Bird
- U-turn
- Quick Attack

Hatterene (F) @ Covert Cloak
Ability: Magic Bounce
Level: 50
EVs: 32 HP / 20 Def / 14 SpD
Modest Nature
- Trick Room
- Protect
- Psychic
- Light Screen

Kilowattrel @ Focus Sash
Ability: Volt Absorb
Level: 50
Tera Type: Poison
EVs: 6 HP / 32 SpA / 28 Spe
Timid Nature
- Thunderbolt
- Air Slash
- Protect
- Tailwind

Golem-Alola @ Magnet
Ability: Galvanize
Level: 50
Tera Type: Electric
EVs: 31 HP / 32 Atk / 3 SpD
Adamant Nature
- Protect
- Explosion
- Double-Edge
- Rock Slide
`;

const PASTE_EV_BASED = `Lucario @ Life Orb
Ability: Inner Focus
Level: 100
Tera Type: Fighting
EVs: 4 HP / 252 Atk / 252 Spe
Jolly Nature
- Close Combat
- Extreme Speed
- Protect
- Swords Dance
`;

const PASTES = [PASTE_GOUGING, PASTE_DIALGA, PASTE_MARSHADOW, PASTE_STARAPTOR];

const DRAFTED = [
	['gougingfire', 'S'], ['walkingwake', 'A'], ['vanilluxe', 'C'], ['zapdosgalar', 'A'], ['impidimp', 'C'],
	['dialgaorigin', 'S'], ['clefairy', 'C'], ['ursaluna', 'B'], ['moltresgalar', 'B'], ['ironhands', 'A'], ['milotic', 'B'],
	['marshadow', 'S'], ['tornadus', 'B'], ['maushold', 'C'], ['blaziken', 'B'], ['frosmoth', 'C'], ['gastrodon', 'C'],
	['staraptormega', 'A'], ['staraptor', 'C'], ['hatterene', 'B'], ['kilowattrel', 'C'], ['golemalola', 'B'],
	['garchomp', 'A'],
];
const UNDRAFTED_IN_PASTES = 'celesteela';
const DRAFTED_WITHOUT_SET = 'garchomp';

function poolData(pastes = PASTES, drafted = DRAFTED)
{
	return { mons: drafted.map(([slug, tier]) => ({ slug, name: slug, tier })), pastes };
}

const validator = TeamValidator.get(VALIDATOR_FORMAT);
const validateSet = (set) => validator.validateSet(set, {});

function signature(set)
{
	return JSON.stringify([baseFormeId(dex, set.species), toID(set.item), toID(set.ability), set.moves.map(toID).sort()]);
}

function eachSeed(pool, check)
{
	for (let seed = 1; seed <= SEED_COUNT; seed++)
		check(generateTeams(pool, new PRNG([seed, seed, seed, seed]), validateSet), seed);
}

test('toStatPoints converts an EV spread to Stat Points and leaves an SP spread alone', () =>
{
	const sp = toStatPoints({ hp: 4, atk: 252, def: 0, spa: 0, spd: 0, spe: 252 });
	assert.deepStrictEqual(sp, { hp: 1, atk: 32, def: 0, spa: 0, spd: 0, spe: 32 });
	const already = { hp: 2, atk: 32, def: 0, spa: 0, spd: 0, spe: 32 };
	assert.deepStrictEqual(toStatPoints(already), already);
});

test('buildPool keeps only drafted Pokemon that have a stored set', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	const slugs = new Set(pool.map((e) => toID(e.slug)));
	assert.ok(!slugs.has(UNDRAFTED_IN_PASTES), 'a pasted but never drafted mon is not in the pool');
	assert.ok(!slugs.has(DRAFTED_WITHOUT_SET), 'a drafted mon with no stored set is not in the pool');
	assert.strictEqual(pool.length, DRAFTED.length - 1);
	for (const entry of pool)
		assert.ok(entry.sets.length > 0, `${entry.slug} has a set`);
});

test('buildPool sets come from the pastes at level 50, keeping the coach nickname', () =>
{
	const pool = buildPool(poolData([...PASTES, PASTE_EV_BASED], [...DRAFTED, ['lucario', 'B']]), dex, Teams);
	const pasted = new Set(PASTES.flatMap((p) => Teams.import(p)).map(signature));
	const nicknames = new Set([...PASTES, PASTE_EV_BASED].flatMap((p) => Teams.import(p)).map((set) => set.name).filter(Boolean));
	for (const entry of pool)
	{
		for (const set of entry.sets)
		{
			assert.ok(set.name === set.species || nicknames.has(set.name), `${set.name} is the paste's nickname, or the species when it had none`);
			assert.strictEqual(set.level, LEVEL);
			if (entry.slug !== 'lucario')
				assert.ok(pasted.has(signature(set)), `${set.species} is a set a coach ran`);
		}
	}
	const lucario = pool.find((e) => e.slug === 'lucario').sets[0];
	assert.deepStrictEqual(lucario.evs, { hp: 1, atk: 32, def: 0, spa: 0, spd: 0, spe: 32 });
});

test('buildPool gives a mega entry only its stone set and the base entry only the others', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	const mega = pool.find((e) => e.slug === 'staraptormega');
	const base = pool.find((e) => e.slug === 'staraptor');
	assert.strictEqual(mega.baseId, base.baseId, 'both formes share one species identity');
	assert.ok(mega.sets.every((s) => toID(s.item) === 'staraptite'));
	assert.ok(base.sets.every((s) => toID(s.item) !== 'staraptite'));
});

test('buildPool counts a set once when it appears in several pastes', () =>
{
	const pool = buildPool(poolData([PASTE_DIALGA, PASTE_DIALGA]), dex, Teams);
	for (const entry of pool)
		assert.strictEqual(entry.sets.length, 1, `${entry.slug} has one set`);
});

test('buildPool drops a mon whose tier is not a league tier', () =>
{
	const pool = buildPool(poolData([PASTE_DIALGA], [['milotic', 'B'], ['clefairy', null]]), dex, Teams);
	assert.deepStrictEqual(pool.map((e) => e.slug), ['milotic']);
});

test('generateTeams gives each side six Pokemon and all twelve are different species', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	eachSeed(pool, (teams, seed) =>
	{
		assert.strictEqual(teams.length, SIDES);
		const ids = teams.flat().map((s) => baseFormeId(dex, s.species));
		for (const team of teams)
			assert.strictEqual(team.length, TEAM_SIZE, `seed ${seed}`);
		assert.strictEqual(new Set(ids).size, TEAM_SIZE * SIDES, `seed ${seed}: ${ids.join(', ')}`);
	});
});

test('generateTeams keeps each side within the tier caps', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	eachSeed(pool, (teams, seed) =>
	{
		for (const team of teams)
		{
			const counts = {};
			for (const set of team)
				counts[set.zstTier] = (counts[set.zstTier] || 0) + 1;
			for (const [tier, count] of Object.entries(counts))
				assert.ok(count <= TIER_CAPS[tier], `seed ${seed}: ${count} ${tier} tiers`);
		}
	});
});

test('generateTeams only fields drafted Pokemon with a set from their pool entry and tier', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	const bySignature = new Map(pool.flatMap((e) => e.sets.map((s) => [signature(s), e])));
	eachSeed(pool, (teams, seed) =>
	{
		for (const set of teams.flat())
		{
			const entry = bySignature.get(signature(set));
			assert.ok(entry, `seed ${seed}: ${set.species} is a stored set of a drafted mon`);
			assert.strictEqual(set.zstTier, entry.tier);
		}
	});
});

test('generateTeams never gives one side two of the same item', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	eachSeed(pool, (teams, seed) =>
	{
		for (const team of teams)
		{
			const items = team.map((s) => toID(s.item)).filter(Boolean);
			assert.strictEqual(new Set(items).size, items.length, `seed ${seed}: ${items.join(', ')}`);
		}
	});
});

test('generateTeams keeps nicknames and never repeats one on a side', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	const nicknamed = pool.flatMap((e) => e.sets).filter((s) => s.name !== s.species);
	assert.ok(nicknamed.length > 0, 'the pastes have nicknames');
	let kept = 0;
	eachSeed(pool, (teams, seed) =>
	{
		for (const team of teams)
		{
			const names = team.map((s) => toID(s.name));
			assert.strictEqual(new Set(names).size, names.length, `seed ${seed}: ${names.join(', ')}`);
			kept += team.filter((s) => s.name !== s.species).length;
		}
	});
	assert.ok(kept > 0, 'nicknamed sets reach the battle with their nickname');
});

test('generateTeams falls back to the species name when a nickname is already taken on that side', () =>
{
	const shared = 'Bob';
	const pool = buildPool(poolData(), dex, Teams).map((e) => ({ ...e, sets: e.sets.map((s) => ({ ...s, name: shared })) }));
	eachSeed(pool, (teams, seed) =>
	{
		for (const team of teams)
		{
			assert.strictEqual(team.filter((s) => s.name === shared).length, 1, `seed ${seed}`);
			for (const set of team)
				assert.ok(set.name === shared || set.name === set.species, `seed ${seed}: ${set.name}`);
		}
	});
});

test('generateTeams skips a set the format would reject', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	const banned = 'Marshadow';
	const rejecting = (set) => (set.species === banned ? [`${banned} is banned`] : validateSet(set));
	for (let seed = 1; seed <= SEED_COUNT; seed++)
	{
		const teams = generateTeams(pool, new PRNG([seed, seed, seed, seed]), rejecting);
		assert.ok(teams.flat().every((s) => s.species !== banned), `seed ${seed}`);
	}
});

test('generateTeams fails with a Random ZST error when the pool is too small', () =>
{
	const pool = buildPool(poolData(), dex, Teams);
	const small = pool.filter((e) => e.tier === 'C' || e.tier === 'B').slice(0, TEAM_SIZE * SIDES - 1);
	assert.throws(() => generateTeams(small, new PRNG([1, 1, 1, 1]), validateSet), /^Error: Random ZST:/);
	const onlyS = pool.filter((e) => e.tier === 'S');
	assert.throws(() => generateTeams(onlyS, new PRNG([1, 1, 1, 1]), validateSet), /^Error: Random ZST:/);
});

test('the Random ZST format is a doubles random format on the champions rules', () =>
{
	const format = Dex.formats.get(FORMAT_ID);
	assert.ok(format.exists, 'the format is registered');
	assert.strictEqual(format.team, 'random');
	assert.strictEqual(format.gameType, 'doubles');
	assert.ok(format.mod.startsWith('champions'), 'champions mechanics apply');
	const fs = require('node:fs');
	const serveClient = fs.readFileSync(path.join(__dirname, '..', 'scripts', 'serve-client.js'), 'utf8');
	assert.match(serveClient.match(/const FORMAT_ALLOW = \[[^\]]*\]/)[0], new RegExp(FORMAT_ID));
});

test('Random ZST has no Sleep Clause while the other league formats keep it', () =>
{
	const sleepClause = (id) => Dex.formats.getRuleTable(Dex.formats.get(id)).has('sleepclausemod');
	assert.strictEqual(sleepClause(FORMAT_ID), false);
	for (const id of ['gen9championsnatdexzstseason4', VALIDATOR_FORMAT, 'gen9championsnatdexscrims'])
		assert.strictEqual(sleepClause(id), true, id);
});

const BATTLE_SCRIPT = `
const { BattleStream } = require(${JSON.stringify(path.join(__dirname, '..', 'lib', 'engine'))}).requireEngine();
const stream = new BattleStream();
let out = '';
let chosen = false;
(async () =>
{
	for await (const chunk of stream)
	{
		out += chunk + '\\n';
		if (!chosen && out.includes('|teampreview'))
		{
			chosen = true;
			stream.write('>p1 team 123456\\n>p2 team 123456');
		}
		if (chosen && out.split('"active":[').length > 2)
			break;
	}
	process.stdout.write(out);
	process.exit(0);
})().catch((e) => { process.stderr.write(String(e && e.stack || e)); process.exit(1); });
stream.write('>start {"formatid":"${FORMAT_ID}","seed":[7,7,7,7]}\\n>player p1 {"name":"Home"}\\n>player p2 {"name":"Away"}');
`;

function runBattle(url)
{
	return new Promise((resolve, reject) =>
	{
		const child = spawn(process.execPath, ['-e', BATTLE_SCRIPT], { env: { ...process.env, DRAFT_RANDOM_POOL_URL: url } });
		let stdout = '';
		let stderr = '';
		child.stdout.on('data', (d) => { stdout += d; });
		child.stderr.on('data', (d) => { stderr += d; });
		child.on('error', reject);
		child.on('exit', (code) => (code === 0 ? resolve(stdout) : reject(new Error(stderr || `exit ${code}`))));
	});
}

test('a Random ZST battle starts with twelve different drafted species and tera only on C tiers', async () =>
{
	const data = poolData();
	const server = http.createServer((req, res) =>
	{
		res.setHeader('Content-Type', 'application/json');
		res.end(JSON.stringify(data));
	});
	await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
	try
	{
		const log = await runBattle(`http://127.0.0.1:${server.address().port}/api/showdown/random-pool`);
		const species = [...log.matchAll(/^\|poke\|p[12]\|([^,|]+)/gm)].map((m) => m[1]);
		assert.strictEqual(species.length, TEAM_SIZE * SIDES, log);
		assert.strictEqual(new Set(species.map((s) => baseFormeId(dex, s))).size, TEAM_SIZE * SIDES);
		const tierOf = new Map(DRAFTED.map(([slug, tier]) => [slug, tier]));
		const drafted = new Set(buildPool(data, dex, Teams).map((e) => e.baseId));
		for (const name of species)
			assert.ok(drafted.has(baseFormeId(dex, name)), `${name} was drafted`);
		const requests = [...log.matchAll(/^\|request\|(.+)$/gm)].map((m) => JSON.parse(m[1])).filter((r) => r.active);
		assert.strictEqual(requests.length, SIDES);
		for (const request of requests)
		{
			request.active.forEach((slot, i) =>
			{
				const pokemon = request.side.pokemon[i];
				const details = pokemon.details.split(',')[0];
				const species = dex.species.get(details);
				const stone = dex.items.get(pokemon.item).megaStone;
				const mega = stone && (typeof stone === 'string' ? stone : stone[species.name] || stone[species.baseSpecies]);
				const slug = [mega && toID(mega), toID(species.name), toID(species.baseSpecies)].find((id) => tierOf.has(id))
					?? DRAFTED.find(([slug]) => baseFormeId(dex, slug) === baseFormeId(dex, details))[0];
				const tier = tierOf.get(slug);
				assert.strictEqual(!!slot.canTerastallize, tier === 'C', `${details} (${tier}) tera`);
			});
		}
	}
	finally
	{
		server.close();
	}
}, { timeout: 60000 });

const PASTE_TERA_BARRED = `Poutygheist (Shedinja) @ Spell Tag
Ability: Wonder Guard
Level: 50
Tera Type: Bug
EVs: 32 Atk / 2 SpA / 32 Spe
Adamant Nature
- Shadow Sneak
- Poltergeist
- String Shot
- Protect

Sableye @ Sitrus Berry
Ability: Prankster
Level: 50
EVs: 32 HP / 32 SpD
Careful Nature
- Fake Out
- Foul Play
- Will-O-Wisp
- Protect

Pelipper @ Damp Rock
Ability: Drizzle
Level: 50
EVs: 32 HP / 32 SpA
Modest Nature
- Hurricane
- Hydro Pump
- Tailwind
- Protect`;

// Two A and four C per side is the only way to field six, so every one of these twelve plays.
const TERA_BARRED_DRAFTED = [
	['walkingwake', 'A'], ['zapdosgalar', 'A'], ['ironhands', 'A'], ['staraptormega', 'A'],
	['vanilluxe', 'C'], ['impidimp', 'C'], ['clefairy', 'C'], ['frosmoth', 'C'], ['gastrodon', 'C'],
	['sableye', 'C'], ['pelipper', 'C'], ['shedinja', 'C'],
];
const TERA_BARRED = 'shedinja';

function teraBarredPoolData()
{
	return {
		mons: TERA_BARRED_DRAFTED.map(([slug, tier]) => ({ slug, name: slug, tier, teraBarred: slug === TERA_BARRED })),
		pastes: [...PASTES, PASTE_TERA_BARRED],
	};
}

test('buildPool and generateTeams mark only a tera barred mon, whatever its tier', () =>
{
	const pool = buildPool(teraBarredPoolData(), dex, Teams);
	assert.deepStrictEqual(pool.filter((e) => e.teraBarred).map((e) => e.slug), [TERA_BARRED]);
	assert.ok(buildPool(poolData(), dex, Teams).every((e) => e.teraBarred === false));
	eachSeed(pool, (teams, seed) =>
	{
		const sets = teams.flat();
		assert.strictEqual(sets.length, TERA_BARRED_DRAFTED.length, `seed ${seed}`);
		for (const set of sets)
			assert.strictEqual(!!set.zstTeraBarred, baseFormeId(dex, set.species) === TERA_BARRED, `seed ${seed}: ${set.species}`);
	});
});

// Leads Shedinja with a C tier partner, then has its side try to Terastallize it.
const TERA_BARRED_SCRIPT = `
const { BattleStream } = require(${JSON.stringify(path.join(__dirname, '..', 'lib', 'engine'))}).requireEngine();
const stream = new BattleStream();
const requests = {};
let out = '';
let side = null;
let tried = false;
const cTier = new Set(${JSON.stringify(TERA_BARRED_DRAFTED.filter(([, tier]) => tier === 'C').map(([slug]) => dex.species.get(slug).name))});
const isBarred = (p) => /^Shedinja\\b/.test(p.details);
(async () =>
{
	for await (const chunk of stream)
	{
		out += chunk + '\\n';
		const lines = chunk.split('\\n');
		if (lines[0] === 'sideupdate' && lines[2].startsWith('|request|'))
			requests[lines[1]] = JSON.parse(lines[2].slice('|request|'.length));
		if (!side && requests.p1 && requests.p2 && requests.p1.teamPreview && requests.p2.teamPreview)
		{
			side = ['p1', 'p2'].find((id) => requests[id].side.pokemon.some(isBarred));
			for (const id of ['p1', 'p2'])
			{
				const team = requests[id].side.pokemon;
				const order = team.map((p, i) => i + 1);
				if (id === side)
				{
					const barred = team.findIndex(isBarred) + 1;
					const partner = team.findIndex((p) => !isBarred(p) && cTier.has(p.details.split(',')[0])) + 1;
					order.sort((a, b) => (b === barred) - (a === barred) || (b === partner) - (a === partner));
				}
				stream.write('>' + id + ' team ' + order.join(''));
				delete requests[id];
			}
		}
		if (side && !tried && requests[side] && requests[side].active)
		{
			tried = true;
			stream.write('>' + side + ' move protect terastallize');
		}
		if (tried && /\\|error\\|/.test(chunk))
			break;
	}
	process.stdout.write(JSON.stringify({ side, request: requests[side], log: out }));
	process.exit(0);
})().catch((e) => { process.stderr.write(String(e && e.stack || e)); process.exit(1); });
stream.write('>start {"formatid":"${FORMAT_ID}","seed":[7,7,7,7]}\\n>player p1 {"name":"Home"}\\n>player p2 {"name":"Away"}');
`;

test('in a Random ZST battle a C tier Shedinja is never offered Tera and the server refuses it, while its C tier partner keeps Tera', async () =>
{
	const data = teraBarredPoolData();
	const server = http.createServer((req, res) =>
	{
		res.setHeader('Content-Type', 'application/json');
		res.end(JSON.stringify(data));
	});
	await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
	try
	{
		const url = `http://127.0.0.1:${server.address().port}/api/showdown/random-pool`;
		const stdout = await new Promise((resolve, reject) =>
		{
			const child = spawn(process.execPath, ['-e', TERA_BARRED_SCRIPT], { env: { ...process.env, DRAFT_RANDOM_POOL_URL: url } });
			let text = '';
			let stderr = '';
			child.stdout.on('data', (d) => { text += d; });
			child.stderr.on('data', (d) => { stderr += d; });
			child.on('error', reject);
			child.on('exit', (code) => (code === 0 ? resolve(text) : reject(new Error(stderr || `exit ${code}`))));
		});
		const { side, request, log } = JSON.parse(stdout);
		assert.ok(side, log);
		const [lead, partner] = request.side.pokemon;
		assert.match(lead.details, /^Shedinja\b/);
		assert.strictEqual(request.active[0].canTerastallize, undefined, 'Shedinja is offered Tera');
		assert.ok(request.active[1].canTerastallize, `${partner.details} (C) keeps Tera`);
		assert.match(log, new RegExp(String.raw`sideupdate\n${side}\n\|error\|\[Invalid choice\][^\n]*Terastal`, 'i'));
	}
	finally
	{
		server.close();
	}
}, { timeout: 60000 });

const ORIGIN_SEASON = 4;
const ORIGIN_WEEKS = [2, 5];

// Each paste brought by its own trainer, the first one to two different weeks.
function originPoolData()
{
	const pastes = PASTES.map((text, i) => ({
		export: text,
		origins: (i === 0 ? ORIGIN_WEEKS : [i + 1]).map((week) => ({ trainer: `Trainer${i}`, season: ORIGIN_SEASON, week })),
	}));
	return poolData(pastes);
}

test('originLabel reads "<trainer> S<season> W<week>" and drops an incomplete origin', () =>
{
	assert.strictEqual(originLabel({ trainer: 'hozer', season: 4, week: 3 }), 'hozer S4 W3');
	for (const bad of [null, {}, { season: 4, week: 3 }, { trainer: ' ', season: 4, week: 3 }, { trainer: 'hozer', week: 3 }, { trainer: 'hozer', season: 4, week: 0 }])
		assert.strictEqual(originLabel(bad), null, JSON.stringify(bad));
});

test('originLabel names a playoff round in place of its week', () =>
{
	assert.strictEqual(originLabel({ trainer: 'hozer', season: 2, week: 10, round: 'Semifinals' }), 'hozer S2 Semifinals');
	assert.strictEqual(originLabel({ trainer: 'hozer', season: 2, week: 3, round: null }), 'hozer S2 W3');
});

test('buildPool keeps every origin of a set once, and a plain string paste has none', () =>
{
	const data = originPoolData();
	data.pastes.push({ ...data.pastes[0], origins: [{ trainer: 'Trainer0', season: ORIGIN_SEASON, week: ORIGIN_WEEKS[0] }, { trainer: 'Other', season: 1, week: 1 }] });
	const pool = buildPool(data, dex, Teams);
	const gouging = pool.find((e) => e.slug === 'gougingfire');
	assert.deepStrictEqual(gouging.origins, [['Trainer0 S4 W2', 'Trainer0 S4 W5', 'Other S1 W1']]);
	for (const entry of buildPool(poolData(), dex, Teams))
		assert.ok(entry.origins.every((o) => o.length === 0), entry.slug);
});

test('generateTeams labels each set with one of its origins, picked at random across battles', () =>
{
	const pool = buildPool(originPoolData(), dex, Teams);
	const seenGouging = new Set();
	eachSeed(pool, (teams, seed) =>
	{
		for (const set of teams.flat())
		{
			const entry = pool.find((e) => e.sets.some((s) => s.species === set.species && s.name === set.name));
			assert.ok(entry.origins.flat().includes(set.zstOrigin), `seed ${seed}: ${set.species} ${set.zstOrigin}`);
			if (baseFormeId(dex, set.species) === 'gougingfire')
				seenGouging.add(set.zstOrigin);
		}
	});
	assert.deepStrictEqual([...seenGouging].sort(), ['Trainer0 S4 W2', 'Trainer0 S4 W5']);
	eachSeed(buildPool(poolData(), dex, Teams), (teams) =>
		assert.ok(teams.flat().every((set) => !('zstOrigin' in set))));
});

// Plays one turn through getPlayerStreams and prints what each audience received.
const ORIGIN_SCRIPT = `
const { BattleStream, getPlayerStreams } = require(${JSON.stringify(path.join(__dirname, '..', 'lib', 'engine'))}).requireEngine();
const streams = getPlayerStreams(new BattleStream());
const seen = { omniscient: '', spectator: '', p1: '', p2: '' };
const read = (name) => (async () =>
{
	for await (const chunk of streams[name])
	{
		seen[name] += chunk + '\\n';
		if (name === 'p1' || name === 'p2')
		{
			if (chunk.includes('|request|') && !chunk.includes('"wait":true'))
				streams[name].write('default');
		}
		if (seen.spectator.includes('|turn|2') && seen.p1.includes('|turn|2') && seen.p2.includes('|turn|2'))
		{
			process.stdout.write(JSON.stringify(seen));
			process.exit(0);
		}
	}
})();
for (const name of Object.keys(seen))
	read(name).catch((e) => { process.stderr.write(String(e && e.stack || e)); process.exit(1); });
streams.omniscient.write('>start {"formatid":"${FORMAT_ID}","seed":[7,7,7,7]}\\n>player p1 {"name":"Home"}\\n>player p2 {"name":"Away"}');
`;

function requestOrigins(text)
{
	const origins = new Set();
	for (const [, json] of text.matchAll(/^\|request\|(.+)$/gm))
	{
		for (const mon of JSON.parse(json).side.pokemon)
			origins.add(mon.zstOrigin);
	}
	return origins;
}

test('a Random ZST player sees the origin of their own mons only, and spectators and the log never do', async () =>
{
	const data = originPoolData();
	const server = http.createServer((req, res) =>
	{
		res.setHeader('Content-Type', 'application/json');
		res.end(JSON.stringify(data));
	});
	await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
	try
	{
		const url = `http://127.0.0.1:${server.address().port}/api/showdown/random-pool`;
		const stdout = await new Promise((resolve, reject) =>
		{
			const child = spawn(process.execPath, ['-e', ORIGIN_SCRIPT], { env: { ...process.env, DRAFT_RANDOM_POOL_URL: url } });
			let text = '';
			let stderr = '';
			child.stdout.on('data', (d) => { text += d; });
			child.stderr.on('data', (d) => { stderr += d; });
			child.on('error', reject);
			child.on('exit', (code) => (code === 0 ? resolve(text) : reject(new Error(stderr || `exit ${code}`))));
		});
		const seen = JSON.parse(stdout);
		const labels = new Set(buildPool(data, dex, Teams).flatMap((e) => e.origins.flat()));
		const own = { p1: requestOrigins(seen.p1), p2: requestOrigins(seen.p2) };
		for (const id of ['p1', 'p2'])
		{
			assert.ok(own[id].size > 0, `${id} got no origins`);
			for (const origin of own[id])
				assert.ok(labels.has(origin), `${id}: ${origin}`);
			const other = id === 'p1' ? 'p2' : 'p1';
			const withoutRequests = seen[id].replace(/^\|request\|.*$/gm, '');
			assert.doesNotMatch(withoutRequests, /zstOrigin/, `${id} outside its request`);
			for (const origin of own[other])
			{
				if (!own[id].has(origin))
					assert.ok(!seen[id].includes(origin), `${id} sees ${other}'s ${origin}`);
			}
		}
		for (const audience of ['spectator', 'omniscient'])
		{
			assert.match(seen[audience], /\|turn\|2/);
			assert.doesNotMatch(seen[audience], /zstOrigin/, audience);
			for (const label of labels)
				assert.ok(!seen[audience].includes(label), `${audience} sees ${label}`);
		}
	}
	finally
	{
		server.close();
	}
}, { timeout: 60000 });
