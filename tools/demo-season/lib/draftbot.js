'use strict';

// Loads the snapshot's copy of the DraftBot JS (never the live DraftBot). Its Paths module reads
// DRAFTBOT_LEAGUE and DRAFTBOT_SHOWDOWN at load, so they point at the demo site copy first.

const fs = require('node:fs');
const path = require('node:path');

const { ParseEntryIds } = require('./builder');
const { SnapshotLayout } = require('./paths');

const SITE_BATTLE_SERVER = 'battle-server';
const ENGINE_PARTS = ['client', 'caches', 'pokemon-showdown'];

function siteEngineDir(siteDir, env = process.env) {
  return env.SHOWDOWN_DIR || path.join(siteDir, SITE_BATTLE_SERVER, ...ENGINE_PARTS);
}

function readManifest(snapshotDir) {
  return JSON.parse(fs.readFileSync(SnapshotLayout(snapshotDir).Manifest, 'utf8'));
}

// The species DraftBot can field, the same set its own league pool keeps (Tools/LeaguePool.js).
function readUniverse(snapshotDir) {
  return new Set(ParseEntryIds(fs.readFileSync(SnapshotLayout(snapshotDir).LeagueInc, 'utf8')));
}

function loadDraftBot({ snapshotDir, siteDir }) {
  process.env.DRAFTBOT_LEAGUE = siteDir;
  process.env.DRAFTBOT_SHOWDOWN = siteEngineDir(siteDir);
  const js = SnapshotLayout(snapshotDir).Js;
  const load = (relative) => require(path.join(js, relative));
  const bot = load('Showdown/Bot');
  const team = load('Showdown/Team');
  return {
    Bot: bot.Bot,
    Decider: bot.Decider,
    Format: team.Format,
    LeagueFormat: team.LeagueFormat,
    ToId: load('Showdown/Protocol').ToId,
    ServeSession: load('Serve/Session').ServeSession,
    SpeciesIndex: load('Tools/LeaguePool').SpeciesIndex,
  };
}

module.exports = { loadDraftBot, readManifest, readUniverse, siteEngineDir };
