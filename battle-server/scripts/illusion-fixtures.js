'use strict';

// Plays headless battles whose teams hold a Zoroark and records, for every switch
// and drag, which mon really entered. The games feed the scraper's Illusion tests:
//
//   node scripts/illusion-fixtures.js [games] [out.json]
//
// Each game carries the omniscient log (what our own server stores), the spectator
// log (what a public replay holds) and the truth, one entry per switch or drag line.

const fs = require('fs');
const path = require('path');
const { requireEngine } = require('../lib/engine');

const { BattleStream, getPlayerStreams, Teams } = requireEngine();
const { RandomPlayerAI } = requireEngine('dist/sim/tools/random-player-ai');

const DEFAULT_GAMES = 8;
const DEFAULT_OUT = path.join(__dirname, '..', '..', 'server.Tests', 'Fixtures', 'illusion-games.json');
const ENTRY_COMMANDS = ['switch', 'drag'];
const FORMATS = ['gen9championsnatdexzstsim', 'gen9customgame', 'gen9customgame@@@!teampreview'];
const MOVE_CHANCE = 0.7;
const MEGA_CHANCE = 0.5;
const SEED_PARTS = 4;
const SEED_STEP = 7919;
const LEVEL = 50;

const SETS = {
	zoroarkHisui: ['Zoroark-Hisui', 'Illusion', 'Focus Sash', ['Shadow Ball', 'Hyper Voice', 'U-turn', 'Nasty Plot']],
	zoroark: ['Zoroark', 'Illusion', 'Life Orb', ['Dark Pulse', 'Flamethrower', 'Sludge Bomb', 'Extrasensory']],
	zorua: ['Zorua', 'Illusion', 'Eviolite', ['Knock Off', 'Snarl', 'Taunt', 'Protect']],
	heatran: ['Heatran', 'Flash Fire', 'Leftovers', ['Magma Storm', 'Earth Power', 'Stealth Rock', 'Roar']],
	slowbro: ['Slowbro', 'Regenerator', 'Rocky Helmet', ['Scald', 'Future Sight', 'Teleport', 'Slack Off']],
	blissey: ['Blissey', 'Natural Cure', 'Heavy-Duty Boots', ['Seismic Toss', 'Wish', 'Heal Bell', 'Toxic']],
	tyranitar: ['Tyranitar', 'Sand Stream', 'Tyranitarite', ['Rock Slide', 'Crunch', 'Dragon Tail', 'Thunder Wave']],
	weezing: ['Weezing-Galar', 'Neutralizing Gas', 'Black Sludge', ['Strange Steam', 'Toxic Spikes', 'Will-O-Wisp', 'Pain Split']],
	ferrothorn: ['Ferrothorn', 'Iron Barbs', 'Leftovers', ['Leech Seed', 'Spikes', 'Power Whip', 'Gyro Ball']],
	ditto: ['Ditto', 'Imposter', 'Choice Scarf', ['Transform']],
	scizor: ['Scizor', 'Technician', 'Scizorite', ['Bullet Punch', 'U-turn', 'Baton Pass', 'Swords Dance']],
	oranguru: ['Oranguru', 'Inner Focus', 'Sitrus Berry', ['Instruct', 'Skill Swap', 'Gastro Acid', 'Psychic']],
	pawmot: ['Pawmot', 'Volt Absorb', 'Leppa Berry', ['Revival Blessing', 'Double Shock', 'Close Combat', 'Fake Out']],
	dragapult: ['Dragapult', 'Clear Body', 'Choice Specs', ['Draco Meteor', 'Shadow Ball', 'U-turn', 'Thunderbolt']],
	whimsicott: ['Whimsicott', 'Prankster', 'Mental Herb', ['Worry Seed', 'Tailwind', 'Moonblast', 'Encore']],
	porygon2: ['Porygon2', 'Trace', 'Eviolite', ['Tri Attack', 'Recover', 'Ally Switch', 'Ice Beam']],
	haxorus: ['Haxorus', 'Mold Breaker', 'Lum Berry', ['Outrage', 'Earthquake', 'Dragon Dance', 'Poison Jab']],
	gardevoir: ['Gardevoir', 'Trace', 'Gardevoirite', ['Hyper Voice', 'Psyshock', 'Healing Wish', 'Mystical Fire']],
};

const TEAMS = [
	['heatran', 'zoroarkHisui', 'slowbro', 'blissey', 'scizor', 'tyranitar'],
	['weezing', 'ferrothorn', 'oranguru', 'ditto', 'haxorus', 'whimsicott'],
	['zoroark', 'dragapult', 'zoroarkHisui', 'porygon2', 'gardevoir', 'pawmot'],
	['zorua', 'tyranitar', 'ferrothorn', 'slowbro', 'whimsicott', 'heatran'],
	['blissey', 'zoroark', 'haxorus', 'weezing', 'scizor', 'oranguru'],
];

function packTeam(keys) {
	return Teams.pack(keys.map((key) => {
		const [species, ability, item, moves] = SETS[key];
		return { name: species, species, ability, item, moves, nature: 'Hardy', gender: '', level: LEVEL, evs: {}, ivs: {} };
	}));
}

function seedFor(game, salt) {
	return Array.from({ length: SEED_PARTS }, (_, part) => (game + 1) * SEED_STEP + salt * (part + 1));
}

function recordEntries(battle, entries) {
	const add = battle.add;
	battle.add = function (...parts) {
		if (ENTRY_COMMANDS.includes(parts[0]) && parts.some(part => typeof part === 'function')) {
			const pokemon = parts[1];
			entries.push({ command: parts[0], ident: String(pokemon), real: pokemon.illusion ? pokemon.details : null });
		}
		return add.apply(this, parts);
	};
}

async function readLog(stream) {
	const lines = [];
	for await (const chunk of stream)
		lines.push(chunk);
	return lines.join('\n');
}

/** One battle: `{ format, exact, public, inputLog, truth }`. */
async function playGame(game) {
	const format = FORMATS[game % FORMATS.length];
	const battleStream = new BattleStream();
	const streams = getPlayerStreams(battleStream);
	const truth = [];
	const ai = { move: MOVE_CHANCE, mega: MEGA_CHANCE };
	new RandomPlayerAI(streams.p1, { ...ai, seed: seedFor(game, 1) }).start();
	new RandomPlayerAI(streams.p2, { ...ai, seed: seedFor(game, 2) }).start();
	const exact = readLog(streams.omniscient);
	const spectator = readLog(streams.spectator);

	const first = TEAMS[game % TEAMS.length];
	const second = TEAMS[(game + 1 + Math.floor(game / TEAMS.length)) % TEAMS.length];
	void streams.omniscient.write(`>start ${JSON.stringify({ formatid: format, seed: seedFor(game, 3) })}`);
	recordEntries(battleStream.battle, truth);
	void streams.omniscient.write(
		`>player p1 ${JSON.stringify({ name: 'Alpha', team: packTeam(first) })}\n` +
		`>player p2 ${JSON.stringify({ name: 'Beta', team: packTeam(second) })}`
	);

	return {
		format,
		exact: await exact,
		public: await spectator,
		inputLog: battleStream.battle.inputLog,
		truth: truth.map(entry => entry.real && entry.real.split(',')[0]),
		entries: truth,
	};
}

async function main() {
	const games = Number(process.argv[2]) || DEFAULT_GAMES;
	const out = process.argv[3] || DEFAULT_OUT;
	const played = [];
	for (let game = 0; game < games; game++) {
		const { format, exact, public: spectator, truth } = await playGame(game);
		played.push({ format, exact, public: spectator, truth });
	}
	fs.mkdirSync(path.dirname(out), { recursive: true });
	fs.writeFileSync(out, JSON.stringify(played));
	const disguised = played.reduce((sum, game) => sum + game.truth.filter(Boolean).length, 0);
	console.log(`${played.length} games, ${disguised} disguised entries -> ${out}`);
}

module.exports = { playGame };

if (require.main === module) {
	main().catch((error) => {
		console.error(error);
		process.exit(1);
	});
}
