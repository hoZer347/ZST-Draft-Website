'use strict';

// Team generator for "[Gen 9 Champions] NatDex Random ZST". The repo file is the source
// of truth; lib/engine.js copies it into the engine as
// dist/data/random-battles/championszst/teams.js, which is where sim/teams.ts
// getGenerator looks for a format on the `championszst` mod. Installed, it reaches the
// engine and the league formats through ../../../; in the repo (the tests) it reaches
// them through lib/engine and ./custom-formats.js, so it stays self-contained.

const path = require('path');

const TIER_CAPS = { S: 1, A: 2, B: 3, C: 4 };
const TEAM_SIZE = 6;
const SIDES = 2;
const LEVEL = 50;
const MAX_STAT_POINTS = 32;
const MAX_TOTAL_STAT_POINTS = 66;
const EV_ROUNDING = 4;
const EVS_PER_STAT_POINT = 8;
const STATS = ['hp', 'atk', 'def', 'spa', 'spd', 'spe'];
const VALIDATION_FORMAT = 'gen9championsnatdexzstsim';
const DEFAULT_POOL_URL = 'http://localhost:5211/api/showdown/random-pool';
const ERROR_PREFIX = 'Random ZST:';
const MAX_NICKNAME_LENGTH = 18;

const INSTALLED = !require('fs').existsSync(path.join(__dirname, 'custom-formats.js'));

function engineModule(name) {
  if (INSTALLED)
    return require(`../../../sim/${name}`);
  return require('../lib/engine').requireEngine(`dist/sim/${name}`);
}

function leagueFormats() {
  return INSTALLED ? require('../../../config/custom-formats.js') : require('./custom-formats.js');
}

function toId(text) {
  return ('' + (text == null ? '' : text)).toLowerCase().replace(/[^a-z0-9]/g, '');
}

function toStatPoints(evs) {
  const source = evs || {};
  const values = STATS.map((stat) => Number(source[stat]) || 0);
  const total = values.reduce((sum, value) => sum + value, 0);
  const evBased = values.some((value) => value > MAX_STAT_POINTS) || total > MAX_TOTAL_STAT_POINTS;
  const result = {};
  STATS.forEach((stat, index) => {
    result[stat] = evBased
      ? Math.floor((values[index] + EV_ROUNDING) / EVS_PER_STAT_POINT)
      : values[index];
  });
  return result;
}

function normaliseSet(source, dex) {
  const set = JSON.parse(JSON.stringify(source));
  const species = dex.species.get(set.species);
  if (species.exists && typeof species.battleOnly === 'string' && species.requiredItem) {
    if (!set.item)
      set.item = species.requiredItem;
    set.species = species.battleOnly;
  }
  set.name = set.name || set.species;
  set.level = LEVEL;
  set.evs = toStatPoints(set.evs);
  return set;
}

function entryMatches(dex, entry, set, formeGrantedByItem) {
  const entrySpecies = dex.species.get(entry.slug);
  const entryIsForme = entrySpecies.exists && typeof entrySpecies.battleOnly === 'string';
  const granted = formeGrantedByItem(dex, dex.items.get(set.item), set.species);
  return entryIsForme
    ? !!granted && granted.id === entrySpecies.id
    : !granted;
}

function originLabel(origin) {
  const trainer = origin && String(origin.trainer || '').trim();
  const season = origin && Number(origin.season);
  const week = origin && Number(origin.week);
  const round = origin && typeof origin.round === 'string' ? origin.round.trim() : '';
  if (!trainer || !(season > 0) || !(round || week > 0))
    return null;
  return round ? `${trainer} S${season} ${round}` : `${trainer} S${season} W${week}`;
}

function pasteParts(paste) {
  if (typeof paste === 'string')
    return { exportText: paste, origins: [] };
  const origins = ((paste && paste.origins) || []).map(originLabel).filter(Boolean);
  return { exportText: (paste && paste.export) || '', origins };
}

function buildPool(data, dex, Teams) {
  const { baseFormeId, formeGrantedByItem } = leagueFormats();
  const entries = [];
  for (const mon of (data && data.mons) || []) {
    const tier = String(mon.tier).toUpperCase();
    if (!Object.prototype.hasOwnProperty.call(TIER_CAPS, tier))
      continue;
    const slug = mon.slug || mon.name;
    entries.push({
      slug,
      name: mon.name || slug,
      tier,
      teraBarred: !!mon.teraBarred,
      baseId: baseFormeId(dex, slug),
      sets: [],
      origins: [],
      seen: new Map(),
    });
  }

  for (const paste of (data && data.pastes) || []) {
    const { exportText, origins } = pasteParts(paste);
    let team = null;
    try { team = Teams.import(exportText); }
    catch { team = null; }
    for (const raw of team || []) {
      if (!raw || !raw.species)
        continue;
      const set = normaliseSet(raw, dex);
      const baseId = baseFormeId(dex, set.species);
      const entry = entries.find((candidate) => candidate.baseId === baseId
        && entryMatches(dex, candidate, set, formeGrantedByItem));
      if (!entry)
        continue;
      const key = JSON.stringify(set);
      if (!entry.seen.has(key)) {
        entry.seen.set(key, entry.sets.length);
        entry.sets.push(set);
        entry.origins.push([]);
      }
      const known = entry.origins[entry.seen.get(key)];
      for (const origin of origins) {
        if (!known.includes(origin))
          known.push(origin);
      }
    }
  }

  return entries
    .filter((entry) => entry.sets.length > 0)
    .map(({ seen, ...entry }) => entry);
}

function generateTeams(pool, prng, validateSet) {
  const order = pool.slice();
  prng.shuffle(order);
  const usedBases = new Set();
  const teams = [];
  for (let side = 0; side < SIDES; side++) {
    const team = [];
    const tierCounts = {};
    const items = new Set();
    const names = new Set();
    for (const entry of order) {
      if (team.length >= TEAM_SIZE)
        break;
      if (usedBases.has(entry.baseId) || (tierCounts[entry.tier] || 0) >= TIER_CAPS[entry.tier])
        continue;
      const candidates = entry.sets.slice();
      prng.shuffle(candidates);
      const chosen = candidates.find((candidate) => {
        const item = toId(candidate.item);
        if (item && items.has(item))
          return false;
        const problems = validateSet({ ...JSON.parse(JSON.stringify(candidate)), name: candidate.species });
        return !problems || problems.length === 0;
      });
      if (!chosen)
        continue;
      const set = JSON.parse(JSON.stringify(chosen));
      const origins = (entry.origins && entry.origins[entry.sets.indexOf(chosen)]) || [];
      if (origins.length)
        set.zstOrigin = origins.length === 1 ? origins[0] : prng.sample(origins);
      set.zstTier = entry.tier;
      if (entry.teraBarred)
        set.zstTeraBarred = true;
      if (set.name.length > MAX_NICKNAME_LENGTH || names.has(toId(set.name)))
        set.name = set.species;
      names.add(toId(set.name));
      team.push(set);
      usedBases.add(entry.baseId);
      tierCounts[entry.tier] = (tierCounts[entry.tier] || 0) + 1;
      if (toId(set.item))
        items.add(toId(set.item));
    }
    if (team.length < TEAM_SIZE)
      throw new Error(`${ERROR_PREFIX} can't build two teams of ${TEAM_SIZE} different Pokemon from the ${pool.length} eligible drafted Pokemon with a usable set (only ${team.length} fit on side ${side + 1}).`);
    teams.push(team);
  }
  return teams;
}

class RandomZstTeams {
  constructor(format, seed) {
    const { PRNG } = engineModule('prng');
    this.format = format;
    this.dex = engineModule('dex').Dex.forFormat(format);
    this.prng = new PRNG(seed || null);
    this.teams = null;
    this.served = 0;
  }

  setSeed(seed) {
    this.prng.setSeed(seed);
  }

  getTeam() {
    if (!this.teams)
      this.teams = this.build();
    const team = this.teams[this.served % SIDES];
    this.served++;
    return team;
  }

  build() {
    const data = leagueFormats().fetchJsonSync(process.env.DRAFT_RANDOM_POOL_URL || DEFAULT_POOL_URL);
    const pool = buildPool(data, this.dex, engineModule('teams').Teams);
    const { TeamValidator } = engineModule('team-validator');
    const validator = TeamValidator.get(VALIDATION_FORMAT);
    return generateTeams(pool, this.prng, (set) => validator.validateSet(set, {}));
  }
}

exports.TIER_CAPS = TIER_CAPS;
exports.TEAM_SIZE = TEAM_SIZE;
exports.SIDES = SIDES;
exports.toStatPoints = toStatPoints;
exports.originLabel = originLabel;
exports.buildPool = buildPool;
exports.generateTeams = generateTeams;
exports.default = RandomZstTeams;
