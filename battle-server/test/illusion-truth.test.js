'use strict';

const { test } = require('node:test');
const assert = require('node:assert');
const { engineDir, hasChampions } = require('../lib/engine');

const skip = hasChampions(engineDir()) ? false : 'no Champions engine built';
const GAMES = 6;
const MARKER_PREFIX = '|zstillusion|';
const ENTRY = /^\|(switch|drag)\|/;

function load() {
	return {
		...require('../showdown-config/chat-plugins/draft-report').illusion,
		playGame: require('../scripts/illusion-fixtures').playGame,
	};
}

function markersByEntry(annotated) {
	const marks = [];
	const lines = annotated.split('\n');
	lines.forEach((line, at) => {
		if (!ENTRY.test(line)) return;
		const next = lines[at + 1] || '';
		marks.push(next.startsWith(MARKER_PREFIX) ? next.split('|')[3].split(',')[0] : null);
	});
	return marks;
}

test('replaying the input log marks exactly the disguised entries with the real mon', { skip }, async () => {
	const { playGame, withIllusionTruth } = load();
	let disguised = 0;
	for (let game = 0; game < GAMES; game++) {
		const played = await playGame(game);
		const annotated = withIllusionTruth(played.exact, played.inputLog);
		assert.strictEqual(annotated.split('\n')[0], MARKER_PREFIX, `game ${game} is marked verified`);
		assert.deepStrictEqual(markersByEntry(annotated), played.truth, `game ${game}`);
		disguised += played.truth.filter(Boolean).length;
	}
	assert.ok(disguised > 0, 'the games held disguised entries');
});

test('the annotation only adds marker lines', { skip }, async () => {
	const { playGame, withIllusionTruth } = load();
	const played = await playGame(0);
	const annotated = withIllusionTruth(played.exact, played.inputLog);
	const stripped = annotated.split('\n').filter(line => !line.startsWith(MARKER_PREFIX)).join('\n');
	assert.strictEqual(stripped, played.exact);
});

test('the real mon never reaches the log as anything but a marker line', { skip }, async () => {
	const { playGame, withIllusionTruth } = load();
	const played = await playGame(0);
	const annotated = withIllusionTruth(played.exact, played.inputLog).split('\n');
	const entry = annotated.findIndex((line, at) => ENTRY.test(line) && (annotated[at + 1] || '').startsWith(MARKER_PREFIX));
	assert.ok(entry >= 0);
	assert.ok(!/Zoroark|Zorua/.test(annotated[entry]), annotated[entry]);
	assert.match(annotated[entry + 1], /Zoroark|Zorua/);
});

test('a log that does not line up with the replay is left alone', { skip }, async () => {
	const { playGame, annotateIllusions, illusionEntries, withIllusionTruth } = load();
	const played = await playGame(0);
	const entries = illusionEntries(played.inputLog);
	assert.strictEqual(annotateIllusions(played.exact, entries.slice(1)), null);
	assert.strictEqual(annotateIllusions(played.exact, entries.slice(0, -1)), null);
	const other = await playGame(1);
	assert.strictEqual(withIllusionTruth(played.exact, other.inputLog), played.exact);
	assert.strictEqual(withIllusionTruth(played.exact, ['>start not json']), played.exact);
	assert.strictEqual(withIllusionTruth(played.exact, undefined), played.exact);
});

test('a battle with no Illusion on either team is not replayed', { skip }, () => {
	const { withIllusionTruth } = load();
	const { Teams } = require('../lib/engine').requireEngine();
	const team = Teams.pack([{ name: 'Heatran', species: 'Heatran', ability: 'Flash Fire', moves: ['Roar'] }]);
	const inputLog = [
		'>start {"formatid":"gen9customgame"}',
		`>player p1 ${JSON.stringify({ name: 'A', team })}`,
		`>player p2 ${JSON.stringify({ name: 'B', team })}`,
	];
	assert.strictEqual(withIllusionTruth('|switch|p1a: Heatran|Heatran|100/100', inputLog), '|switch|p1a: Heatran|Heatran|100/100');
});
