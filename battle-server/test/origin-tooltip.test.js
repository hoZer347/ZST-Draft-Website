'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const net = require('node:net');
const path = require('node:path');
const { spawn } = require('node:child_process');
const test = require('node:test');
const vm = require('node:vm');

const { originFor, installOriginTooltip, ORIGIN_TOOLTIP } = require('../lib/client-origin-tooltip');

const SERVER_START_MS = 15000;
const CLIENT_ROOT = path.join(__dirname, '..', 'client', 'play.pokemonshowdown.com');
const TOOLTIP_SCRIPT = 'js/battle-tooltips.js';
const built = fs.existsSync(path.join(CLIENT_ROOT, ...TOOLTIP_SCRIPT.split('/')));
const CLIENT_FILES = ['js/battledata.js', 'data/typechart.js', 'data/pokedex.js', 'data/moves.js', 'data/items.js', 'data/abilities.js', 'js/battle-scene-stub.js', 'js/battle.js', TOOLTIP_SCRIPT];
const ORIGIN = 'hozer S4 W3';
const LINE = `<br /><small><em>${ORIGIN}</em></small>`;

function freePort()
{
	return new Promise((resolve, reject) =>
	{
		const server = net.createServer();
		server.on('error', reject);
		server.listen(0, '127.0.0.1', () =>
		{
			const { port } = server.address();
			server.close(() => resolve(port));
		});
	});
}

async function servedShell(t)
{
	const port = await freePort();
	const child = spawn(process.execPath, [path.join(__dirname, '..', 'scripts', 'serve-client.js')], {
		env: { ...process.env, PORT: String(port), TIER_SYNC: 'off' },
		stdio: ['ignore', 'pipe', 'inherit'],
	});
	t.after(() => child.kill());
	await new Promise((resolve, reject) =>
	{
		const timer = setTimeout(() => reject(new Error('serve-client did not start')), SERVER_START_MS);
		child.stdout.on('data', (d) =>
		{
			if (/serve-client\] http/.test(d))
			{
				clearTimeout(timer);
				resolve();
			}
		});
		child.on('exit', (code) => reject(new Error(`serve-client exited ${code}`)));
	});
	return new Promise((resolve, reject) =>
	{
		http.get({ host: '127.0.0.1', port, path: '/' }, (res) =>
		{
			const chunks = [];
			res.on('data', (c) => chunks.push(c));
			res.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
		}).on('error', reject);
	});
}

function stubTooltips()
{
	function BattleTooltips(battle)
	{
		this.battle = battle;
	}
	BattleTooltips.prototype.showPokemonTooltip = function (clientPokemon)
	{
		return `<h2>${clientPokemon ? clientPokemon.ident : 'none'} L50<br />types</h2><p>HP</p>`;
	};
	return BattleTooltips;
}

const BATTLE_LOG = { escapeHTML: (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;') };

test('originFor reads the server Pokemon, else the own side team by ident or, before it is sent out, by details, and never the foe', () =>
{
	const mySide = {};
	const foeSide = {};
	const battle = { mySide, myPokemon: [{ ident: 'p1: Plain', details: 'Gengar, L50' }, { ident: 'p1: Chompy', details: 'Garchomp, L50', zstOrigin: ORIGIN }] };
	const unsent = (details) => ({ side: mySide, ident: '', checkDetails: (d) => d === details });
	assert.equal(originFor(battle, unsent('Garchomp, L50'), null), ORIGIN);
	assert.equal(originFor(battle, unsent('Gengar, L50'), null), '');
	assert.equal(originFor(battle, null, { zstOrigin: ORIGIN }), ORIGIN);
	assert.equal(originFor(battle, null, {}), '');
	assert.equal(originFor(battle, { side: mySide, ident: 'p1: Chompy' }, null), ORIGIN);
	assert.equal(originFor(battle, { side: mySide, ident: 'p1: Plain' }, null), '');
	assert.equal(originFor(battle, { side: foeSide, ident: 'p1: Chompy' }, null), '');
	assert.equal(originFor({ mySide }, { side: mySide, ident: 'p1: Chompy' }, null), '', 'a spectator has no team');
});

test('installOriginTooltip puts the escaped origin under the name once, and reports a missing tooltip method', () =>
{
	const BattleTooltips = stubTooltips();
	assert.equal(installOriginTooltip(BattleTooltips, BATTLE_LOG, originFor), true);
	assert.equal(installOriginTooltip(BattleTooltips, BATTLE_LOG, originFor), true);
	const tips = new BattleTooltips({ mySide: null, myPokemon: null });
	assert.equal(tips.showPokemonTooltip({ ident: 'a' }, { zstOrigin: ORIGIN }), `<h2>a L50${LINE}<br />types</h2><p>HP</p>`);
	assert.equal(tips.showPokemonTooltip({ ident: 'a' }, { zstOrigin: '<b>x</b> S1 W1' }), '<h2>a L50<br /><small><em>&lt;b&gt;x&lt;/b&gt; S1 W1</em></small><br />types</h2><p>HP</p>');
	assert.equal(tips.showPokemonTooltip({ ident: 'a' }, {}), '<h2>a L50<br />types</h2><p>HP</p>');
	assert.equal(installOriginTooltip(undefined, BATTLE_LOG, originFor), false);
	assert.equal(installOriginTooltip(function () {}, BATTLE_LOG, originFor), false);
});

test('the injected script logs an error when the client has no tooltip method', () =>
{
	const errors = [];
	const context = vm.createContext({ console: { error: (m) => errors.push(m) }, BattleLog: BATTLE_LOG });
	context.window = context;
	vm.runInContext(ORIGIN_TOOLTIP.replace(/<\/?script>/g, ''), context);
	assert.equal(errors.length, 1);
	assert.match(errors[0], /showPokemonTooltip is missing/);
});

function loadClient(shell)
{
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
	const injected = [...shell.matchAll(/<script>([\s\S]*?)<\/script>/g)].map((m) => m[1]).filter((s) => s.includes('zstOriginTooltip'));
	assert.equal(injected.length, 1, 'the shell carries the origin tooltip once');
	vm.runInContext(injected[0], context);
	return context;
}

const BATTLE = `
var battle = new Battle({ id: 'battle-test' });
battle.add('|player|p1|Home|1');
battle.add('|player|p2|Away|1');
battle.add('|poke|p1|Garchomp, L50|');
battle.add('|poke|p2|Gengar, L50|');
battle.myPokemon = [{
	ident: 'p1: Chompy', details: 'Garchomp, L50', condition: '100/100',
	stats: { atk: 1, def: 1, spa: 1, spd: 1, spe: 1 }, moves: ['earthquake'],
	baseAbility: 'roughskin', item: 'choicescarf', zstOrigin: ${JSON.stringify(ORIGIN)},
}];
var tips = new BattleTooltips(battle);
var mine = battle.p1.pokemon[0];
var foe = battle.p2.pokemon[0];
var preview = tips.showPokemonTooltip(mine);
battle.add('|switch|p1a: Chompy|Garchomp, L50|100/100');
battle.add('|switch|p2a: Gengar|Gengar, L50|100/100');
battle.seekTurn(Infinity);
({
	preview: preview,
	active: tips.showPokemonTooltip(battle.p1.active[0], battle.myPokemon[0], true),
	icon: tips.showPokemonTooltip(battle.p1.active[0]),
	foe: tips.showPokemonTooltip(battle.p2.active[0]),
});
`;

test('in the served client a player\'s own mon tooltips carry the origin under the name and the foe\'s never do', { skip: !built && 'client not built' }, async (t) =>
{
	const shell = await servedShell(t);
	assert.ok(shell.indexOf(TOOLTIP_SCRIPT) < shell.indexOf('zstOriginTooltip'), 'the origin script runs after battle-tooltips.js');
	const NAME_THEN_ORIGIN = new RegExp(`^<h2>(?:(?!<br />).)*${LINE}<br />`);
	const { preview, active, icon, foe } = vm.runInContext(BATTLE, loadClient(shell));
	assert.match(preview, NAME_THEN_ORIGIN);
	assert.match(active, /^<h2>Chompy/);
	assert.match(active, NAME_THEN_ORIGIN);
	assert.match(icon, NAME_THEN_ORIGIN);
	assert.match(foe, /^<h2>Gengar/);
	assert.ok(!foe.includes(ORIGIN), foe);
});
