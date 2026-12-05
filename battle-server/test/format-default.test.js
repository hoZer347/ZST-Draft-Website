'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const net = require('node:net');
const path = require('node:path');
const { spawn } = require('node:child_process');
const test = require('node:test');
const vm = require('node:vm');

const RANDOM_ZST = 'gen9championsnatdexrandomzst';
const SCRIMS = 'gen9championsnatdexscrims';
const SEASON = 'gen9championsnatdexzstseason4';
const GONE = 'gen9formatthatnolongerexists';
const MAIN_MENU = '/js/oldclient/client-mainmenu.js';
const SERVER_START_MS = 15000;
const CLIENT_ROOT = path.join(__dirname, '..', 'client', 'play.pokemonshowdown.com');
const built = fs.existsSync(path.join(CLIENT_ROOT, ...MAIN_MENU.split('/')));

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

function request(port, url)
{
	return new Promise((resolve, reject) =>
	{
		http.get({ host: '127.0.0.1', port, path: url }, (res) =>
		{
			const chunks = [];
			res.on('data', (c) => chunks.push(c));
			res.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
		}).on('error', reject);
	});
}

async function startServeClient(t)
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
	return port;
}

function chain()
{
	const target = function () {};
	const proxy = new Proxy(target, {
		get: (_, key) => (key === 'length' ? 0 : key === 'each' ? () => proxy : () => proxy),
		apply: () => proxy,
	});
	return proxy;
}

function serverFormats()
{
	const shown = { effectType: 'Format', searchShow: true, challengeShow: true };
	return {
		gen9randombattle: { ...shown, id: 'gen9randombattle', name: '[Gen 9] Random Battle' },
		[SEASON]: { ...shown, id: SEASON, name: '[Gen 9 Champions] NatDex ZST Season 4' },
		[RANDOM_ZST]: { ...shown, id: RANDOM_ZST, name: '[Gen 9 Champions] NatDex Random ZST' },
		[SCRIMS]: { ...shown, id: SCRIMS, name: '[Gen 9 Champions] NatDex Scrims' },
	};
}

// One page load over stubs; `saved` plays localStorage, so it survives reloads.
function loadClient(source, saved)
{
	const extend = (proto) =>
	{
		function View() {}
		View.prototype = proto;
		return View;
	};
	const context = vm.createContext({
		jQuery: chain(),
		$: chain(),
		Room: { extend },
		Popup: { extend },
		BattleFormats: serverFormats(),
		BattleLog: { escapeHTML: (s) => (typeof s === 'string' ? s : ''), escapeFormat: (s) => s },
		_: { isEmpty: (o) => !o || !Object.keys(o).length },
		Storage: {
			prefs(prop, value)
			{
				if (value === undefined)
					return saved[prop];
				saved[prop] = value;
				return true;
			},
		},
		console,
	});
	context.window = context;
	vm.runInContext(source, context);
	const menu = new context.MainMenuRoom();
	context.app = { rooms: { '': menu } };
	return { context, menu };
}

function formatOf(html)
{
	return /name="format" value="([^"]*)"/.exec(html)[1];
}

function searchForm(menu)
{
	return formatOf(menu.renderFormats());
}

function challengeForm(menu)
{
	return formatOf(menu.renderFormats(undefined));
}

function pick(context, format, onselect)
{
	const popup = Object.create(context.FormatPopup.prototype);
	popup.$form = chain();
	popup.sourceEl = chain();
	popup.close = () => {};
	if (onselect)
		popup.onselect = onselect;
	popup.selectFormat(format);
}

test('the queue and challenge format dropdowns open on Random ZST, then on the last format picked', { skip: !built && 'client not built' }, async (t) =>
{
	const port = await startServeClient(t);
	const source = await request(port, MAIN_MENU);
	const saved = {};

	const first = loadClient(source, saved);
	assert.equal(searchForm(first.menu), RANDOM_ZST, 'queue form with nothing saved');
	assert.equal(challengeForm(first.menu), RANDOM_ZST, 'challenge form with nothing saved');

	pick(first.context, SCRIMS);
	assert.equal(challengeForm(first.menu), SCRIMS, 'challenge form after picking in the queue form');
	assert.equal(searchForm(first.menu), SCRIMS, 'queue form after picking');

	const reloaded = loadClient(source, saved);
	assert.equal(searchForm(reloaded.menu), SCRIMS, 'queue form after a reload');
	assert.equal(challengeForm(reloaded.menu), SCRIMS, 'challenge form after a reload');

	pick(reloaded.context, SEASON);
	const again = loadClient(source, saved);
	assert.equal(challengeForm(again.menu), SEASON, 'a pick in the challenge form is remembered too');
});

test('a remembered format the server no longer offers falls back to Random ZST', { skip: !built && 'client not built' }, async (t) =>
{
	const port = await startServeClient(t);
	const source = await request(port, MAIN_MENU);
	const saved = {};
	const { context } = loadClient(source, saved);
	pick(context, GONE);

	const { menu } = loadClient(source, saved);
	assert.equal(searchForm(menu), RANDOM_ZST);
	assert.equal(challengeForm(menu), RANDOM_ZST);
});

test('an explicit format (a challenge back, a rematch) still wins over the remembered one', { skip: !built && 'client not built' }, async (t) =>
{
	const port = await startServeClient(t);
	const source = await request(port, MAIN_MENU);
	const saved = {};
	const { context, menu } = loadClient(source, saved);
	pick(context, SCRIMS);
	assert.equal(formatOf(menu.renderFormats(SEASON)), SEASON);
	assert.equal(formatOf(menu.renderFormats(RANDOM_ZST, true)), RANDOM_ZST);
});

test('a picker with its own handler (teambuilder, watch) does not change the remembered format', { skip: !built && 'client not built' }, async (t) =>
{
	const port = await startServeClient(t);
	const source = await request(port, MAIN_MENU);
	const saved = {};
	const { context } = loadClient(source, saved);
	pick(context, SCRIMS);
	pick(context, SEASON, () => {});

	const { menu } = loadClient(source, saved);
	assert.equal(searchForm(menu), SCRIMS);
});

test('the shell format filter leaves the remembered format on the Battle! button', async (t) =>
{
	const port = await startServeClient(t);
	const shell = await request(port, '/');
	const filter = [...shell.matchAll(/<script>([\s\S]*?)<\/script>/g)].map((m) => m[1])
		.find((s) => s.includes('app.parseFormats') && s.includes('searchShow'));
	assert.ok(filter, 'format filter injected');

	const button = { value: SCRIMS };
	const buttons = { length: 1, each: (fn) => fn(0, button) };
	const menu = { curFormat: SCRIMS, $: () => buttons, updateFormats() {} };
	const window = { BattleFormats: serverFormats() };
	const context = vm.createContext({
		window,
		app: { parseFormats() {}, rooms: { '': menu } },
		setInterval: (fn) =>
		{
			fn();
			return 0;
		},
		clearInterval() {},
		setTimeout() {},
	});
	window.app = context.app;
	vm.runInContext(filter, context);

	assert.equal(button.value, SCRIMS);
	assert.equal(menu.curFormat, SCRIMS);
	assert.equal(window.BattleFormats.gen9randombattle.challengeShow, false, 'random battle still hidden');
});
