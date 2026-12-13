'use strict';

const fs = require('node:fs');
const path = require('node:path');

const { createApi } = require('./lib/api');
const { createBotFactory } = require('./lib/bots');
const { loadConfig, requireUser, RESERVED_PORTS } = require('./lib/config');
const { createDraftDriver } = require('./lib/draft');
const { loadDraftBot, readManifest, readUniverse, siteEngineDir } = require('./lib/draftbot');
const { captureConsoleErrors, createLog } = require('./lib/log');
const { DataRoot, SiteDir, SnapshotDir, SnapshotLayout } = require('./lib/paths');
const { choosePorts } = require('./lib/ports');
const { createSeasonDriver } = require('./lib/season');
const { readState, updateState } = require('./lib/state');
const { userAccount } = require('./lib/coaches');

const LOOPBACK = 'http://127.0.0.1';
const SHOWDOWN_SOCKET = 'ws://127.0.0.1';
const SHOWDOWN_PATH = '/showdown/websocket';
const PREPARE_FLAG = '--prepare';
const OURS_FLAG = '--ours';

function parseOurs(argv) {
  const at = argv.indexOf(OURS_FLAG);
  return at < 0 ? [] : argv[at + 1].split(',').filter(Boolean).map(Number);
}

async function prepare(dataRoot, config, argv) {
  const chosen = await choosePorts({ dataRoot, defaults: config.Ports, ours: parseOurs(argv) });
  for (const port of Object.values(chosen.Ports)) {
    if (RESERVED_PORTS.includes(port)) throw new Error(`port ${port} is reserved`);
  }
  process.stdout.write(`${JSON.stringify(chosen)}\n`);
}

async function main() {
  const argv = process.argv.slice(2);
  const dataRoot = DataRoot();
  const config = loadConfig({ dataRoot });
  if (argv.includes(PREPARE_FLAG)) return prepare(dataRoot, config, argv);

  const user = requireUser(config);
  const ports = readState(dataRoot).Ports;
  if (!ports) throw new Error('state.json has no ports: run with --prepare first');
  const log = createLog(dataRoot);
  captureConsoleErrors(log);
  const snapshotDir = SnapshotDir();
  const siteDir = SiteDir();
  const paths = SnapshotLayout(snapshotDir);
  const manifest = readManifest(snapshotDir);
  const draftbot = loadDraftBot({ snapshotDir, siteDir });
  const dex = JSON.parse(fs.readFileSync(paths.Dex, 'utf8'));
  const api = createApi({ baseUrl: `${LOOPBACK}:${ports.Dotnet}` });
  const admin = userAccount(user);

  const session = new draftbot.ServeSession({
    Exe: paths.DraftDecideExe,
    ExeArgs: ['--players', paths.Leagues],
    DexPath: paths.Dex,
  });
  const draft = createDraftDriver({
    api,
    config,
    user,
    manifest,
    session,
    speciesIndex: draftbot.SpeciesIndex,
    species: dex.Species,
    universe: readUniverse(snapshotDir),
    log,
  });

  const engine = require(path.join(siteDir, 'battle-server', 'lib', 'engine.js')).requireEngine();
  const builder = require('./lib/builder').CreateBuilder({ SnapshotDir: snapshotDir });
  builder.Start();
  let fatal = null;
  const bots = createBotFactory({
    draftbot,
    snapshotDir,
    dex,
    showdownUrl: `${SHOWDOWN_SOCKET}:${ports.Showdown}${SHOWDOWN_PATH}`,
    accepted: [draftbot.Format, draftbot.LeagueFormat],
    log,
    onFatal: (error) => {
      fatal = error;
      log(`fatal: ${error.message}`);
      shutdown();
    },
  });
  let season = null;
  const shutdown = () => {
    draft.stop();
    season?.stop();
  };
  process.on('SIGINT', shutdown);
  process.on('SIGTERM', shutdown);

  try {
    log(`engine ${siteEngineDir(siteDir)}`);
    const drafted = await draft.run();
    if (drafted.Stopped) return;
    updateState(dataRoot, { Phase: 'Season', LeagueId: drafted.leagueId });
    log(`draft complete, league ${drafted.leagueId}`);
    season = createSeasonDriver({
      api,
      admin,
      config,
      user,
      manifest,
      builder,
      bots,
      toId: draftbot.ToId,
      formats: { Sim: draftbot.Format, League: draftbot.LeagueFormat },
      pack: (text) => engine.Teams.pack(engine.Teams.import(text)),
      leagueId: drafted.leagueId,
      log,
    });
    const result = await season.run();
    if (fatal !== null) throw fatal;
    if (!result.Stopped) updateState(dataRoot, { Phase: 'Done' });
    log(result.Stopped ? 'stopped' : 'season complete');
  } finally {
    await bots.closeAll();
    builder.Close();
    session.Close();
  }
}

main().then(() => process.exit(0)).catch((error) => {
  createLog(DataRoot())(`fatal: ${error.stack ?? error.message}`);
  process.exit(1);
});
