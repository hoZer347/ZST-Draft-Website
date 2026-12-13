'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const { startedUrl, watchStart } = require('../showdown-config/chat-plugins/draft-report').started;

const ROOM_ID = 'battle-gen9championszstseason4-42';
const PREVIEW_LOG = '|player|p1|Alice|\n|poke|p1|Garchomp|\n|teampreview';

function fakeBattle() {
	const lines = [];
	const room = {
		roomid: ROOM_ID,
		add(line) { lines.push(line); return room; },
		getLog() { return lines.join('\n'); },
	};
	return { room, lines };
}

function nextTick() {
	return new Promise(resolve => setImmediate(resolve));
}

test('startedUrl prefers DRAFT_STARTED_URL', () => {
	assert.strictEqual(startedUrl({
		DRAFT_STARTED_URL: 'http://x/started-here',
		DRAFT_REPORT_URL: 'http://x/api/showdown/report',
	}), 'http://x/started-here');
});

test('startedUrl swaps the report segment of DRAFT_REPORT_URL', () => {
	assert.strictEqual(startedUrl({ DRAFT_REPORT_URL: 'http://localhost:5211/api/showdown/report' }), 'http://localhost:5211/api/showdown/started');
	assert.strictEqual(startedUrl({ DRAFT_REPORT_URL: 'https://x/api/showdown/report?a=1' }), 'https://x/api/showdown/started?a=1');
});

test('startedUrl is empty when nothing is configured', () => {
	assert.strictEqual(startedUrl({}), '');
});

test('team preview sends the room log and id once the update is in', async () => {
	const battle = fakeBattle();
	const sent = [];
	watchStart(battle, payload => sent.push(payload));
	for (const line of PREVIEW_LOG.split('\n'))
		battle.room.add(line);
	assert.strictEqual(sent.length, 0);
	battle.room.add('|t:|123');
	await nextTick();
	assert.deepStrictEqual(sent, [{ log: `${PREVIEW_LOG}\n|t:|123`, roomId: ROOM_ID }]);
});

test('team preview then start sends only once', async () => {
	const battle = fakeBattle();
	const sent = [];
	watchStart(battle, payload => sent.push(payload));
	battle.room.add('|teampreview');
	await nextTick();
	battle.room.add('|start');
	battle.room.add('|start');
	await nextTick();
	assert.strictEqual(sent.length, 1);
});

test('a battle without team preview sends on start', async () => {
	const battle = fakeBattle();
	const sent = [];
	watchStart(battle, payload => sent.push(payload));
	battle.room.add('|start');
	await nextTick();
	assert.strictEqual(sent.length, 1);
});

test('other lines send nothing', async () => {
	const battle = fakeBattle();
	const sent = [];
	watchStart(battle, payload => sent.push(payload));
	['|j|Alice', '|player|p1|Alice|', '|c|Alice||start', '|poke|p1|Garchomp|'].forEach(line => battle.room.add(line));
	await nextTick();
	assert.strictEqual(sent.length, 0);
});

test('a throwing sender never breaks the room', async () => {
	const battle = fakeBattle();
	watchStart(battle, () => { throw new Error('boom'); });
	assert.doesNotThrow(() => battle.room.add('|start'));
	await nextTick();
	assert.deepStrictEqual(battle.lines, ['|start']);
});

test('a battle without a room is ignored', () => {
	assert.doesNotThrow(() => watchStart({}, () => {}));
	assert.doesNotThrow(() => watchStart(null, () => {}));
});
