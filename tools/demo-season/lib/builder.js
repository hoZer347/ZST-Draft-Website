'use strict';

// Builds a Showdown export team for a net bot: the roster and the foe's roster are mapped to
// the compiled draft universe (Sim/Draft/League.inc EntryIds), BuildHost.exe answers with six
// SetSpecs, and the snapshot's own Tools/ReplayPastes.js turns them into text.

const fs = require('node:fs');
const path = require('node:path');

const paths = require('./paths');

const LEVEL = 50;
const MIN_TEAM = 6;
const HIDDEN_POWER_NAME = 'Hidden Power';
const ENTRY_IDS_PATTERN = /EntryIds\[EntryCount\]\s*=\s*\{([^}]*)\}/;
const STAT_LABELS = ['HP', 'Atk', 'Def', 'SpA', 'SpD', 'Spe'];
const DEX_FILE = ['Sim', 'Dex', 'Dex.json'];

function Strip(text) {
  return String(text ?? '').toLowerCase().replace(/[^a-z0-9]/g, '');
}

function ParseEntryIds(text) {
  const match = ENTRY_IDS_PATTERN.exec(text);
  if (match === null) {
    throw new Error('League.inc has no EntryIds table');
  }
  return [...match[1].matchAll(/"([^"]*)"/g)].map(found => found[1]);
}

function CreateIndex(entryIds, speciesIds) {
  const byEntry = new Map(entryIds.map((id, index) => [Strip(id), index]));
  const known = new Set(speciesIds.map(Strip));
  return { byEntry, known };
}

function MapMon(mon, index) {
  for (const key of [mon.slug, mon.name]) {
    const found = index.byEntry.get(Strip(key));
    if (found !== undefined) {
      return found;
    }
  }
  return null;
}

function MapRoster(mons, index, warn = () => {}) {
  const entries = [];
  for (const mon of mons) {
    const entry = MapMon(mon, index);
    if (entry === null) {
      warn(`no draft entry for ${mon.name ?? mon.slug}`);
    } else {
      entries.push(entry);
    }
  }
  return entries;
}

function MovesWithHiddenPower(set, paste, hiddenPowerTypes) {
  return paste.Moves.map(move => (move === HIDDEN_POWER_NAME && hiddenPowerTypes[set.HpType]
    ? `${HIDDEN_POWER_NAME} [${hiddenPowerTypes[set.HpType]}]`
    : move));
}

function ExportSet(paste, moves) {
  const lines = [paste.Item === '' ? paste.Name : `${paste.Name} @ ${paste.Item}`];
  if (paste.Ability !== '') {
    lines.push(`Ability: ${paste.Ability}`);
  }
  lines.push(`Level: ${LEVEL}`);
  if (paste.Evs.length > 0) {
    lines.push(`EVs: ${paste.Evs.map(ev => `${ev.Value} ${STAT_LABELS.includes(ev.Stat) ? ev.Stat : ev.Id}`).join(' / ')}`);
  }
  lines.push(`${paste.Nature} Nature`);
  for (const move of moves) {
    lines.push(`- ${move}`);
  }
  return lines.join('\n');
}

function SetsToExport(sets, setPaste, hiddenPowerTypes) {
  return sets
    .map(set => ExportSet(setPaste(set), MovesWithHiddenPower(set, setPaste(set), hiddenPowerTypes)))
    .join('\n\n');
}

function HiddenPowerTypes(dex) {
  const types = dex.Types.map(name => name.toLowerCase())
    .filter(name => !['normal', 'fairy', 'stellar', '???', 'dark'].includes(name));
  return ['dark', ...types].map(name => name[0].toUpperCase() + name.slice(1));
}

function CreateBuilder({ SnapshotDir, Env = process.env }) {
  const layout = paths.SnapshotLayout(SnapshotDir ?? paths.SnapshotDir(Env));
  const dex = JSON.parse(fs.readFileSync(layout.Dex, 'utf8'));
  const index = CreateIndex(
    ParseEntryIds(fs.readFileSync(layout.LeagueInc, 'utf8')),
    dex.Species.map(species => species.Id),
  );
  const hiddenPowerTypes = HiddenPowerTypes(dex);
  let session = null;
  let setPaste = null;

  const Start = () => {
    if (session !== null) {
      return;
    }
    Object.assign(process.env, paths.SnapshotEnv(Env));
    const { ServeSession } = require(path.join(layout.Js, 'Serve', 'Session.js'));
    ({ SetPaste: setPaste } = require(path.join(layout.Js, 'Tools', 'ReplayPastes.js')));
    session = new ServeSession({
      Exe: layout.BuildHostExe,
      ExeArgs: ['--leagues', layout.Leagues],
      DexPath: layout.Dex,
    });
  };

  const BuildTeam = async ({ Trainer, Roster, Foe, Seed = 0, Warn = () => {} }) => {
    Start();
    const own = MapRoster(Roster, index, Warn);
    const foe = MapRoster(Foe, index, Warn);
    if (own.length < MIN_TEAM || foe.length === 0) {
      throw new Error(`cannot build: ${own.length} playable roster mons and ${foe.length} foe mons`);
    }
    const reply = await session.Request({ cmd: 'build', Trainer, Roster: own, Foe: foe, Seed });
    if (reply.type !== 'team') {
      throw new Error(`BuildHost: ${reply.message ?? JSON.stringify(reply)}`);
    }
    return SetsToExport(reply.Sets, setPaste, hiddenPowerTypes);
  };

  const Close = () => {
    if (session !== null) {
      session.Close();
      session = null;
    }
  };

  return { Start, BuildTeam, Close };
}

module.exports = {
  CreateBuilder,
  CreateIndex,
  ExportSet,
  HiddenPowerTypes,
  MapMon,
  MapRoster,
  MovesWithHiddenPower,
  ParseEntryIds,
  SetsToExport,
  Strip,
};
