'use strict';

// Deploy check: a Heatran-Mega team must validate on the league's NatDex ZST format
// against the engine this checkout resolves (SHOWDOWN_DIR, else the client cache).
//
//   node scripts/check-heatran-mega.js

const { requireEngine } = require('../lib/engine');

const FORMAT_ID = 'gen9championsnatdexzstsim';
const FILLER = [['Garchomp', 'Rough Skin', 'Leftovers'], ['Gengar', 'Cursed Body', 'Black Sludge'], ['Blissey', 'Natural Cure', 'Sitrus Berry'], ['Corviknight', 'Pressure', 'Lum Berry'], ['Rotom-Wash', 'Levitate', 'Shell Bell']];
const SET = {
	nature: 'Modest',
	evs: { hp: 0, atk: 0, def: 0, spa: 32, spd: 0, spe: 0 },
	ivs: { hp: 31, atk: 31, def: 31, spa: 31, spd: 31, spe: 31 },
	level: 50,
};
const TEAM = [
	{ ...SET, name: 'Heatran', species: 'Heatran', item: 'Heatranite', ability: 'Flash Fire', moves: ['Magma Storm'] },
	...FILLER.map(([species, ability, item]) => ({ ...SET, name: species, species, item, ability, moves: ['Protect'] })),
];

const { TeamValidator, Dex } = requireEngine('dist/sim');
const mega = Dex.forFormat(FORMAT_ID).species.get('Heatran-Mega');
const problems = TeamValidator.get(FORMAT_ID).validateTeam(TEAM);
console.log(`${mega.name} exists: ${mega.exists}`);
console.log(problems ? problems.join('\n') : `${FORMAT_ID}: team valid`);
process.exit(mega.exists && !problems ? 0 : 1);
