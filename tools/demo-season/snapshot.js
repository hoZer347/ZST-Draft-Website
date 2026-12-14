'use strict';

// Freezes a consistent copy of the DraftBot nets and code the demo season needs into
// <data root>\draftbot\<iteration>\ (see lib/paths.js). Read-only on DraftBot: only the
// named files are copied, training keeps rewriting them, so the copy is repeated until
// the checkpoint iteration, population.json and every source file's size and time are the
// same before and after it. BuildHost, Decide and DraftDecide are compiled from the copied
// sources by BuildHost.cmd, run from a shell so the RAM gate sees the CUDA compile: when the
// copy lacks any current host exe this stops and names the command, and a second run carries
// on. Then every chosen battler is joined to BattlerFull.bin and the result is proved: each
// head loads, each Decide.exe starts on its joined net, each builder answers a build, and
// the copied JS modules load.
//
//   node tools/demo-season/snapshot.js [--force] [--no-current]

const childProcess = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const paths = require('./lib/paths');

const BOT_COUNT = 7;
const MAX_ATTEMPTS = 5;
const STEP_TIMEOUT_MS = 600000;
const SMOKE_TIMEOUT_MS = 300000;
const PARTIAL_SUFFIX = '.partial';
const COMPILE_NEEDED_EXIT = 2;
const OBSERVED_FILE = 'observed.json';
const SOURCE_EXTENSIONS = new Set(['.h', '.cuh', '.inc', '.cmd', '.cu']);
const BUILD_INPUTS = ['BuildHost.cu', 'BuildHost.cmd'];
const SOURCE_SKIPPED = new Set(['Bin', 'Leagues', 'Weights', 'Tests', 'Anchors', 'node_modules']);
const JS_EXTENSIONS = new Set(['.js', '.json']);
const SIM_FORMAT_KEY = 'Format';
const TRAINER_FILES = ['Drafter.bin', 'Builder.bin', 'Battler.bin'];
const LEAGUE_FILES = ['population.json', 'League.json', 'checkpoint.json', 'Trunk.bin', 'BuilderTrunk.bin'];
const SAMPLE_ROSTER = [0, 1, 2, 3, 4, 5];
const SAMPLE_FOE = [6, 7, 8, 9, 10, 11];
const SAMPLE_SEED = 1;
const ENGINE_FREE_MODULES = [
  'Showdown/Bot.js',
  'Showdown/Client.js',
  'Showdown/Team.js',
  'Serve/Session.js',
  'League/Season.js',
  'League/Bots.js',
  'Tools/Paths.js',
];
const ENGINE_MODULES = ['Tools/Spec.js', 'Tools/ReplayPastes.js', 'Tools/LeaguePool.js'];
const ENGINE_RELATIVE = ['battle-server', 'client', 'caches', 'pokemon-showdown'];

class LoadFailure extends Error {}

class CompileNeeded extends Error {}

function Log(message) {
  console.log(`snapshot: ${message}`);
}

function ReadJson(file) {
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

function WriteJsonAtomic(file, value) {
  const temporary = `${file}.tmp`;
  fs.writeFileSync(temporary, `${JSON.stringify(value, null, 2)}\n`);
  fs.renameSync(temporary, file);
}

function Remove(target) {
  fs.rmSync(target, { recursive: true, force: true });
}

function CopyFile(from, to) {
  fs.mkdirSync(path.dirname(to), { recursive: true });
  fs.copyFileSync(from, to);
}

function WalkFiles(root, accept, skippedDirs = new Set()) {
  const found = [];
  const visit = dir => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        if (!skippedDirs.has(entry.name)) {
          visit(full);
        }
      } else if (entry.isFile() && accept(entry.name)) {
        found.push(path.relative(root, full));
      }
    }
  };
  visit(root);
  return found;
}

function TopFiles(root, accept) {
  return fs.readdirSync(root, { withFileTypes: true })
    .filter(entry => entry.isFile() && accept(entry.name))
    .map(entry => entry.name);
}

function ChooseTrainers(population) {
  const ranked = [...population.Trainers]
    .sort((a, b) => b.Power - a.Power || a.Trainer - b.Trainer)
    .map(row => row.Trainer);
  const bots = ranked.slice(0, BOT_COUNT);
  const best = population.Best;
  return { Bots: bots, Best: best, All: [...new Set([...bots, best])].sort((a, b) => a - b) };
}

function LeagueFileList(trainers) {
  return [
    ...LEAGUE_FILES,
    ...trainers.flatMap(trainer => TRAINER_FILES.map(file => path.join(`Trainer${trainer}`, file))),
  ];
}

function Observe(leagues) {
  const checkpoint = ReadJson(path.join(leagues, 'checkpoint.json'));
  const populationText = fs.readFileSync(path.join(leagues, 'population.json'), 'utf8');
  const population = JSON.parse(populationText);
  const chosen = ChooseTrainers(population);
  const stats = {};
  for (const file of LeagueFileList(chosen.All)) {
    const stat = fs.statSync(path.join(leagues, file));
    stats[file] = `${stat.size}:${stat.mtimeMs}`;
  }
  return { Iteration: checkpoint.Iteration, PopulationText: populationText, Chosen: chosen, Stats: stats };
}

function SameObservation(a, b) {
  return a !== null
    && b !== null
    && a.Iteration === b.Iteration
    && a.PopulationText === b.PopulationText
    && JSON.stringify(a.Stats) === JSON.stringify(b.Stats);
}

function CopyLeagues(leagues, staging, observed) {
  for (const file of LeagueFileList(observed.Chosen.All)) {
    CopyFile(path.join(leagues, file), path.join(staging, 'Leagues', file));
  }
}

function CopyCode(draftBot, staging) {
  const sim = path.join(draftBot, 'Sim');
  for (const file of WalkFiles(sim, name => SOURCE_EXTENSIONS.has(path.extname(name)), SOURCE_SKIPPED)) {
    CopyFile(path.join(sim, file), path.join(staging, 'src', 'Sim', file));
  }
  const isJs = name => JS_EXTENSIONS.has(path.extname(name));
  for (const folder of ['Showdown', 'Serve', 'League']) {
    for (const file of TopFiles(path.join(draftBot, folder), isJs)) {
      CopyFile(path.join(draftBot, folder, file), path.join(staging, 'js', folder, file));
    }
  }
  const tools = path.join(draftBot, 'Tools');
  for (const file of WalkFiles(tools, isJs)) {
    CopyFile(path.join(tools, file), path.join(staging, 'js', 'Tools', file));
  }
  const ws = path.join(draftBot, 'Showdown', 'node_modules', 'ws');
  for (const file of WalkFiles(ws, () => true)) {
    CopyFile(path.join(ws, file), path.join(staging, 'js', 'Showdown', 'node_modules', 'ws', file));
  }
  const dex = path.join(draftBot, 'Sim', 'Dex', 'Dex.json');
  CopyFile(dex, path.join(staging, 'Dex', 'Dex.json'));
  CopyFile(dex, path.join(staging, 'js', 'Sim', 'Dex', 'Dex.json'));
  const config = ReadJson(path.join(draftBot, 'Config.json'));
  fs.writeFileSync(
    path.join(staging, 'js', 'Config.json'),
    `${JSON.stringify({ [SIM_FORMAT_KEY]: config[SIM_FORMAT_KEY] }, null, 2)}\n`,
  );
}

function NeedsCompile(layout) {
  const exes = [layout.BuildHostExe, layout.DecideExe, layout.DraftDecideExe];
  if (!exes.every(exe => fs.existsSync(exe))) {
    return true;
  }
  const exeTime = Math.min(...exes.map(exe => fs.statSync(exe).mtimeMs));
  return BUILD_INPUTS.some(file => fs.statSync(path.join(__dirname, file)).mtimeMs > exeTime);
}

function JoinBattlers(layout, trainers) {
  for (const trainer of trainers) {
    const dir = layout.TrainerDir(trainer);
    const result = childProcess.spawnSync(layout.BuildHostExe, [
      'join',
      '--trunk', path.join(layout.Leagues, 'Trunk.bin'),
      '--head', path.join(dir, 'Battler.bin'),
      '--out', layout.BattlerFull(trainer),
    ], { encoding: 'utf8', timeout: STEP_TIMEOUT_MS });
    if (result.status !== 0) {
      throw new LoadFailure(`join for trainer ${trainer} failed: ${result.stderr}${result.error?.message ?? ''}`);
    }
  }
  Log(`joined ${trainers.length} battlers`);
}

async function VerifyDecide(layout, trainers) {
  const { ServeSession } = require(path.join(layout.Js, 'Serve', 'Session.js'));
  for (const trainer of trainers) {
    const session = new ServeSession({
      Exe: layout.DecideExe,
      DexPath: layout.Dex,
      WeightsPath: layout.BattlerFull(trainer),
    });
    try {
      const reply = await session.Request({ cmd: 'ping' });
      if (reply.type !== 'pong') {
        throw new LoadFailure(`Decide.exe ping on trainer ${trainer} answered ${JSON.stringify(reply)}`);
      }
    } catch (error) {
      throw error instanceof LoadFailure ? error : new LoadFailure(`Decide.exe on trainer ${trainer}: ${error.message}`);
    } finally {
      session.Close();
    }
  }
  Log(`Decide.exe answered ping on ${trainers.length} joined nets`);
}

async function VerifyBuilders(layout, trainers) {
  const { ServeSession } = require(path.join(layout.Js, 'Serve', 'Session.js'));
  const session = new ServeSession({
    Exe: layout.BuildHostExe,
    ExeArgs: ['--leagues', layout.Leagues],
    DexPath: layout.Dex,
  });
  try {
    const pong = await session.Request({ cmd: 'ping' });
    if (pong.type !== 'pong') {
      throw new Error(`BuildHost ping answered ${JSON.stringify(pong)}`);
    }
    for (const trainer of trainers) {
      const reply = await session.Request({
        cmd: 'build',
        Trainer: trainer,
        Roster: SAMPLE_ROSTER,
        Foe: SAMPLE_FOE,
        Seed: SAMPLE_SEED,
      });
      if (reply.type !== 'team' || reply.Sets.length === 0) {
        throw new Error(`BuildHost build for trainer ${trainer} answered ${JSON.stringify(reply)}`);
      }
    }
  } catch (error) {
    throw error;
  } finally {
    session.Close();
  }
  Log(`BuildHost built a team for ${trainers.length} trainers`);
}

function EnginePath() {
  return process.env[paths.SHOWDOWN_VARIABLE] || path.join(paths.SiteDir(), ...ENGINE_RELATIVE);
}

function SmokeRequire(layout) {
  const engine = EnginePath();
  const engineReady = fs.existsSync(engine);
  const modules = engineReady ? [...ENGINE_FREE_MODULES, ...ENGINE_MODULES] : ENGINE_FREE_MODULES;
  const script = modules
    .map(module => `require(${JSON.stringify(path.join(layout.Js, module))});`)
    .join('');
  const result = childProcess.spawnSync(process.execPath, ['-e', script], {
    encoding: 'utf8',
    timeout: SMOKE_TIMEOUT_MS,
    env: { ...process.env, ...paths.SnapshotEnv() },
  });
  if (result.status !== 0) {
    throw new Error(`the copied JS does not load: ${result.stderr}`);
  }
  Log(`required ${modules.length} modules from the snapshot`);
  if (!engineReady) {
    Log(`not checked (engine not at ${engine}): ${ENGINE_MODULES.join(', ')}`);
  }
}

function WriteManifest(layout, observed, trainers) {
  WriteJsonAtomic(layout.Manifest, {
    Iteration: observed.Iteration,
    Best: observed.Chosen.Best,
    Bots: observed.Chosen.Bots,
    Trainers: trainers,
    CopiedAt: new Date().toISOString(),
  });
}

function Stage(draftBot, observed, snapshotDir) {
  const staging = `${snapshotDir}${PARTIAL_SUFFIX}`;
  Remove(staging);
  CopyLeagues(path.join(draftBot, 'Sim', 'Player', 'Leagues'), staging, observed);
  CopyCode(draftBot, staging);
  return staging;
}

function NewestUnfinished(env = process.env) {
  const root = paths.SnapshotsRoot(env);
  if (!fs.existsSync(root)) {
    return null;
  }
  const copies = fs.readdirSync(root, { withFileTypes: true })
    .filter(entry => entry.isDirectory())
    .map(entry => paths.SnapshotLayout(path.join(root, entry.name)))
    .filter(layout => !fs.existsSync(layout.Manifest) && fs.existsSync(path.join(layout.Dir, OBSERVED_FILE)))
    .map(layout => ({ Layout: layout, Observed: ReadJson(path.join(layout.Dir, OBSERVED_FILE)) }))
    .sort((a, b) => b.Observed.Iteration - a.Observed.Iteration);
  return copies.length > 0 ? copies[0] : null;
}

async function Freeze(options) {
  const draftBot = paths.DraftBotDir();
  const leagues = path.join(draftBot, 'Sim', 'Player', 'Leagues');
  if (!fs.existsSync(path.join(leagues, 'checkpoint.json'))) {
    throw new Error(`no DraftBot Leagues at ${leagues}: set ${paths.DRAFTBOT_VARIABLE}`);
  }
  const unfinished = options.Force ? null : NewestUnfinished();
  if (unfinished !== null) {
    Log(`iteration ${unfinished.Observed.Iteration} is copied at ${unfinished.Layout.Dir}, finishing it`);
    await Finish(unfinished.Layout, unfinished.Observed);
    return unfinished;
  }
  for (let attempt = 1; attempt <= MAX_ATTEMPTS; attempt++) {
    const before = Observe(leagues);
    if (before === null) {
      Log('population.json and checkpoint.json disagree (training is writing), retrying');
      continue;
    }
    const snapshotDir = paths.SnapshotDirOf(before.Iteration);
    const layout = paths.SnapshotLayout(snapshotDir);
    if (fs.existsSync(layout.Manifest) && !options.Force) {
      Log(`iteration ${before.Iteration} is already frozen at ${snapshotDir}`);
      return { Layout: layout, Observed: before };
    }
    Log(`copying iteration ${before.Iteration}, trainers ${before.Chosen.All.join(', ')}`);
    const staging = Stage(draftBot, before, snapshotDir);
    const after = Observe(leagues);
    if (!SameObservation(before, after)) {
      Log('training wrote while copying, copying again');
      Remove(staging);
      continue;
    }
    WriteJsonAtomic(path.join(staging, OBSERVED_FILE), before);
    Remove(snapshotDir);
    fs.renameSync(staging, snapshotDir);
    try {
      await Finish(layout, before);
    } catch (error) {
      if (error instanceof LoadFailure && attempt < MAX_ATTEMPTS) {
        Log(`${error.message}; copying again`);
        Remove(snapshotDir);
        continue;
      }
      throw error;
    }
    return { Layout: layout, Observed: before };
  }
  throw new Error(`no consistent snapshot after ${MAX_ATTEMPTS} attempts`);
}

async function Finish(layout, observed) {
  const trainers = observed.Chosen.All;
  if (NeedsCompile(layout)) {
    const script = path.join(__dirname, 'BuildHost.cmd');
    throw new CompileNeeded(`BuildHost.exe, Decide.exe or DraftDecide.exe is missing or older than its source: run "${script}" "${layout.Dir}", then run this again`);
  }
  JoinBattlers(layout, trainers);
  await VerifyDecide(layout, trainers);
  await VerifyBuilders(layout, trainers);
  SmokeRequire(layout);
  WriteManifest(layout, observed, trainers);
}

async function Main() {
  const args = new Set(process.argv.slice(2));
  const { Layout, Observed } = await Freeze({ Force: args.has('--force') });
  if (!args.has('--no-current')) {
    fs.mkdirSync(paths.SnapshotsRoot(), { recursive: true });
    WriteJsonAtomic(paths.CurrentFile(), {
      Snapshot: path.basename(Layout.Dir),
      Iteration: Observed.Iteration,
      UpdatedAt: new Date().toISOString(),
    });
  }
  Log(`ready: ${Layout.Dir} (iteration ${Observed.Iteration})`);
}

if (require.main === module) {
  Main().catch(error => {
    console.error(`snapshot: ${error.message}`);
    process.exit(error instanceof CompileNeeded ? COMPILE_NEEDED_EXIT : 1);
  });
}

module.exports = { ChooseTrainers, CopyCode, LeagueFileList, NeedsCompile, NewestUnfinished, SameObservation, WalkFiles };
