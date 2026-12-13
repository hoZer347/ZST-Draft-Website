'use strict';

// DRAFTLEAGUE_DEMO_ROOT  data root (default %LOCALAPPDATA%\DraftLeague\demo-season)
// DRAFTBOT_DIR           the DraftBot checkout (default <repo root>\..\DraftBot)
//
// DraftBot's snapshot JS (Tools/Paths.js) finds the League checkout through DRAFTBOT_LEAGUE:
// its LeagueLib is <DRAFTBOT_LEAGUE>\battle-server\lib and its Showdown engine is
// <DRAFTBOT_LEAGUE>\battle-server\client\caches\pokemon-showdown (DRAFTBOT_SHOWDOWN overrides
// the engine). SnapshotEnv() returns both for a child process, pointing at the demo site copy.

const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const DATA_ROOT_VARIABLE = 'DRAFTLEAGUE_DEMO_ROOT';
const DRAFTBOT_VARIABLE = 'DRAFTBOT_DIR';
const LEAGUE_VARIABLE = 'DRAFTBOT_LEAGUE';
const SHOWDOWN_VARIABLE = 'DRAFTBOT_SHOWDOWN';
const LOCAL_APP_DATA_VARIABLE = 'LOCALAPPDATA';
const DATA_FOLDERS = ['DraftLeague', 'demo-season'];
const FALLBACK_LOCAL = ['AppData', 'Local'];
const DRAFTBOT_FOLDER = 'DraftBot';
const SNAPSHOT_FOLDER = 'draftbot';
const SITE_FOLDER = 'site';
const CURRENT_FILE = 'current.json';
const MANIFEST_FILE = 'manifest.json';
const REPO_DEPTH = ['..', '..', '..'];

function DataRoot(env = process.env) {
  if (env[DATA_ROOT_VARIABLE]) {
    return path.resolve(env[DATA_ROOT_VARIABLE]);
  }
  const local = env[LOCAL_APP_DATA_VARIABLE] || path.join(os.homedir(), ...FALLBACK_LOCAL);
  return path.join(local, ...DATA_FOLDERS);
}

function RepoRoot() {
  return path.resolve(__dirname, ...REPO_DEPTH);
}

function DraftBotDir(env = process.env, repoRoot = RepoRoot()) {
  if (env[DRAFTBOT_VARIABLE]) {
    return path.resolve(env[DRAFTBOT_VARIABLE]);
  }
  return path.resolve(repoRoot, '..', DRAFTBOT_FOLDER);
}

function SnapshotsRoot(env = process.env) {
  return path.join(DataRoot(env), SNAPSHOT_FOLDER);
}

function CurrentFile(env = process.env) {
  return path.join(SnapshotsRoot(env), CURRENT_FILE);
}

function SiteDir(env = process.env) {
  return path.join(DataRoot(env), SITE_FOLDER);
}

function SnapshotDirOf(iteration, env = process.env) {
  return path.join(SnapshotsRoot(env), String(iteration));
}

function ReadCurrent(env = process.env) {
  const file = CurrentFile(env);
  if (!fs.existsSync(file)) {
    throw new Error(`no DraftBot snapshot yet: run tools/demo-season/snapshot.js (missing ${file})`);
  }
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

function SnapshotDir(env = process.env) {
  const current = ReadCurrent(env);
  const dir = path.join(SnapshotsRoot(env), current.Snapshot);
  if (!fs.existsSync(path.join(dir, MANIFEST_FILE))) {
    throw new Error(`${CURRENT_FILE} names ${current.Snapshot} but ${dir} has no ${MANIFEST_FILE}`);
  }
  return dir;
}

function SnapshotLayout(snapshotDir) {
  return {
    Dir: snapshotDir,
    Bin: path.join(snapshotDir, 'Bin'),
    DecideExe: path.join(snapshotDir, 'Bin', 'Decide.exe'),
    DraftDecideExe: path.join(snapshotDir, 'Bin', 'DraftDecide.exe'),
    BuildHostExe: path.join(snapshotDir, 'Bin', 'BuildHost.exe'),
    Dex: path.join(snapshotDir, 'Dex', 'Dex.json'),
    Leagues: path.join(snapshotDir, 'Leagues'),
    Js: path.join(snapshotDir, 'js'),
    Src: path.join(snapshotDir, 'src'),
    LeagueInc: path.join(snapshotDir, 'src', 'Sim', 'Draft', 'League.inc'),
    Manifest: path.join(snapshotDir, MANIFEST_FILE),
    TrainerDir: trainer => path.join(snapshotDir, 'Leagues', `Trainer${trainer}`),
    BattlerFull: trainer => path.join(snapshotDir, 'Leagues', `Trainer${trainer}`, 'BattlerFull.bin'),
  };
}

function SnapshotEnv(env = process.env) {
  const result = { [LEAGUE_VARIABLE]: SiteDir(env) };
  if (env[SHOWDOWN_VARIABLE]) {
    result[SHOWDOWN_VARIABLE] = env[SHOWDOWN_VARIABLE];
  }
  return result;
}

module.exports = {
  CURRENT_FILE,
  DATA_ROOT_VARIABLE,
  DRAFTBOT_VARIABLE,
  LEAGUE_VARIABLE,
  MANIFEST_FILE,
  SHOWDOWN_VARIABLE,
  CurrentFile,
  DataRoot,
  DraftBotDir,
  ReadCurrent,
  RepoRoot,
  SiteDir,
  SnapshotDir,
  SnapshotDirOf,
  SnapshotEnv,
  SnapshotLayout,
  SnapshotsRoot,
};
