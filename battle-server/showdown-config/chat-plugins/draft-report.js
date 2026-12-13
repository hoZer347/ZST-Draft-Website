'use strict';

// Draft League auto-report plugin.
//
// On every finished battle, POST the full battle log to the .NET league server,
// which works out which scheduled match it was (by mapping each side's mons to
// the team that drafted them) and records the result + standings + stats. Games
// that aren't league matches (scrims, teambuilder test battles) are acknowledged
// and ignored server-side, so this fires harmlessly for all battles.
//
// A battle whose teams may hold Illusion is replayed from its input log first, and
// the log is sent with a |zstillusion| line after each disguised switch-in naming
// the mon really entering. The server keeps those lines out of the replay it serves.
//
// Installed into the bundled server's dist/server/chat-plugins/ on start by
// scripts/showdown.js (which also sets DRAFT_REPORT_URL and the secret-file env),
// so this repo file stays the source of truth and survives an `npm install`.

const fs = require('fs');
const http = require('http');
const https = require('https');
const path = require('path');

const ILLUSION_MARKER = 'zstillusion';
const ILLUSION_ABILITY = 'illusion';
const ENTRY_COMMANDS = ['switch', 'drag'];
const START_LINES = ['|teampreview', '|start'];
const REPORT_SEGMENT = 'report';
const STARTED_SEGMENT = 'started';
const INSTALLED = !fs.existsSync(path.join(__dirname, '..', 'custom-formats.js'));

function readSecret() {
	try { return fs.readFileSync(process.env.DRAFT_REPORT_SECRET_FILE || '', 'utf8').trim(); }
	catch { return ''; }
}

// Pull each side's ACTUAL brought team out of the battle input log and export it
// to pokepaste text: the real build (moves/items/EVs/Tera), straight from the
// submitted team data, not guessed from the public replay. Best-effort: any hiccup
// just yields nulls and the report still goes without the pastes.
function exportsFromInputLog(battle) {
	const out = { p1: null, p2: null };
	try {
		const input = battle && battle.inputLog;
		if (!Array.isArray(input)) return out;
		const Teams = global.Teams || require('pokemon-showdown').Teams;
		for (const line of input) {
			const m = /^>player (p[12]) (.*)$/.exec(line);
			if (!m) continue;
			const packed = JSON.parse(m[2]).team;
			if (packed) out[m[1]] = Teams.export(Teams.unpack(packed)) || null;
		}
	} catch { /* leave nulls */ }
	return out;
}

function toId(text) {
	return String(text).toLowerCase().replace(/[^a-z0-9]/g, '');
}

function simModule(name) {
	if (INSTALLED)
		return require(`../../sim/${name}`);
	return require('../../lib/engine').requireEngine(`dist/sim/${name}`);
}

function mayHoldIllusion(inputLog) {
	const Teams = global.Teams || simModule('teams').Teams;
	let sides = 0;
	for (const line of inputLog) {
		const m = /^>player (p[1-4]) (.*)$/.exec(line);
		if (!m) continue;
		const team = Teams.unpack(JSON.parse(m[2]).team || '');
		if (!team || !team.length) return true;
		if (team.some(set => !set.ability || toId(set.ability) === ILLUSION_ABILITY)) return true;
		sides++;
	}
	return sides === 0;
}

// Illusion shows the disguise in every log channel, the omniscient one included, so
// the log alone never says which entries were really a Zoroark. The input log replays
// the battle exactly, and the replayed Pokemon objects do know. Returns one entry per
// switch or drag, in order: the ident the log shows and, for a disguised entry, the
// real mon's details.
function illusionEntries(inputLog) {
	const { BattleStream } = simModule('battle-stream');
	const stream = new BattleStream();
	const entries = [];
	let hooked = false;
	for (const line of inputLog) {
		void stream.write(line);
		if (hooked || !stream.battle) continue;
		hooked = true;
		const battle = stream.battle;
		const add = battle.add;
		battle.add = function (...parts) {
			if (ENTRY_COMMANDS.includes(parts[0]) && parts.some(part => typeof part === 'function')) {
				const pokemon = parts[1];
				entries.push({ command: parts[0], ident: String(pokemon), real: pokemon.illusion ? pokemon.details : null });
			}
			return add.apply(this, parts);
		};
	}
	return entries;
}

// The log with a bare marker line on top (identities verified) and one marker after
// each disguised entry naming the real mon. Null when the entries do not line up with
// the log's own switch and drag lines one for one.
function annotateIllusions(log, entries) {
	const out = [`|${ILLUSION_MARKER}|`];
	let next = 0;
	for (const line of log.split('\n')) {
		out.push(line);
		const command = ENTRY_COMMANDS.find(c => line.startsWith(`|${c}|`));
		if (!command) continue;
		const entry = entries[next++];
		if (!entry || entry.command !== command || !line.startsWith(`|${command}|${entry.ident}|`)) return null;
		if (entry.real) out.push(`|${ILLUSION_MARKER}|${entry.ident}|${entry.real}`);
	}
	return next === entries.length ? out.join('\n') : null;
}

// Best-effort: a replay that fails or disagrees with the log leaves the log as it is,
// and the league server falls back to inferring the Zoroark from the log.
function withIllusionTruth(log, inputLog) {
	try {
		if (!Array.isArray(inputLog) || !mayHoldIllusion(inputLog)) return log;
		return annotateIllusions(log, illusionEntries(inputLog)) || log;
	} catch {
		return log;
	}
}

function post(url, payload) {
	const secret = readSecret();
	if (!url || !secret) return; // not configured (or .NET hasn't written the secret yet)

	let target;
	try { target = new URL(url); } catch { return; }
	const body = JSON.stringify(payload);
	const lib = target.protocol === 'https:' ? https : http;
	const req = lib.request({
		method: 'POST',
		hostname: target.hostname,
		port: target.port,
		path: target.pathname,
		headers: {
			'Content-Type': 'application/json',
			'Content-Length': Buffer.byteLength(body),
			'X-Report-Secret': secret,
		},
	}, res => { res.resume(); }); // drain the response; we don't need the body
	// A reporting failure must never affect the battle/server.
	req.on('error', () => {});
	req.write(body);
	req.end();
}

function postReport(log, p1Export, p2Export) {
	post(process.env.DRAFT_REPORT_URL, { log, p1Export, p2Export });
}

// DRAFT_STARTED_URL, else the report URL with its last path segment swapped for "started".
function startedUrl(env) {
	if (env.DRAFT_STARTED_URL) return env.DRAFT_STARTED_URL;
	const report = env.DRAFT_REPORT_URL;
	if (!report) return '';
	return report.replace(new RegExp(`/${REPORT_SEGMENT}(?=[?#]|$)`), `/${STARTED_SEGMENT}`);
}

// Wraps the battle room's add so the first |teampreview or |start line schedules one
// send({ log, roomId }) once the whole update is in the log.
function watchStart(battle, send) {
	const room = battle && battle.room;
	if (!room || typeof room.add !== 'function') return;
	const add = room.add;
	let fired = false;
	room.add = function (...args) {
		const result = add.apply(this, args);
		try {
			const line = args[0];
			if (!fired && typeof line === 'string' && START_LINES.some(prefix => line.startsWith(prefix))) {
				fired = true;
				setImmediate(() => {
					try { send({ log: room.getLog(-1), roomId: room.roomid }); } catch { /* never throw out of a start hook */ }
				});
			}
		} catch { /* never throw out of a start hook */ }
		return result;
	};
}

exports.handlers = {
	// Signature from Chat.runHandlers('onBattleCreate', battle, playerids) in rooms.ts.
	onBattleCreate(battle) {
		try {
			watchStart(battle, payload => {
				const url = startedUrl(process.env);
				if (url) post(url, payload);
			});
		} catch { /* never throw out of a battle-create hook */ }
	},

	// Signature from RoomBattle.end(): (battle, winnerid, playerids). We only need
	// the battle's room log, which by now includes team preview and the |win| line.
	onBattleEnd(battle) {
		try {
			const log = battle?.room?.getLog?.(-1);
			if (log) { const ex = exportsFromInputLog(battle); postReport(withIllusionTruth(log, battle.inputLog), ex.p1, ex.p2); }
		} catch { /* never throw out of a battle-end hook */ }
	},
};

exports.started = { startedUrl, watchStart };
exports.illusion = { ILLUSION_MARKER, illusionEntries, annotateIllusions, withIllusionTruth };
