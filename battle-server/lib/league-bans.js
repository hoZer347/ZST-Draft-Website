'use strict';

// The list of every move and item the league format knows, each flagged by whether the
// format's own rules ban it. Backs the site's Moves / Items bans tab (scripts/ban-catalog.js).

const { requireEngine } = require('./engine');
const { explicitRuleTable } = require('../showdown-config/custom-formats');

const PROBE_SPECIES = 'Smeargle';
const PROBE_ABILITY = 'Own Tempo';
const PROBE_LEVEL = 50;

function probeSet(move, item) {
  return {
    name: PROBE_SPECIES,
    species: PROBE_SPECIES,
    ability: PROBE_ABILITY,
    level: PROBE_LEVEL,
    moves: move ? [move] : [],
    item: item || '',
  };
}

// The engine gives each Hidden Power type the base move's id under a longer name.
function isVariant(move) {
  return move.id !== move.name.toLowerCase().replace(/[^a-z0-9]/g, '');
}

function byName(a, b) {
  return a.name < b.name ? -1 : a.name > b.name ? 1 : 0;
}

// True when the format would accept the probe set as far as this one move or item goes.
function probePasses(validator, format, set, problem) {
  if (problem) return false;
  const setHas = {};
  const teamHas = {};
  for (const [rule] of validator.ruleTable) {
    if ('!+-*'.includes(rule.charAt(0))) continue;
    const subformat = validator.dex.formats.get(rule);
    if (!subformat.onValidateSet) continue;
    const problems = subformat.onValidateSet.call(validator, set, format, setHas, teamHas);
    if (problems && problems.length) return false;
  }
  if (!format.onValidateSet) return true;
  const own = format.onValidateSet.call(validator, set, format, setHas, teamHas);
  return !(own && own.length);
}

function buildCatalog(formatName) {
  const { TeamValidator } = requireEngine();
  const validator = TeamValidator.get(formatName);
  const format = validator.format;
  const dex = validator.dex;
  const original = validator.ruleTable;
  const ruleTable = explicitRuleTable(original, dex);
  validator.ruleTable = ruleTable;
  try {
    const moves = [];
    for (const move of dex.moves.all()) {
      if (!move.exists || move.isZ || move.isMax || move.realMove || isVariant(move)) continue;
      const banned = !!ruleTable.check(`move:${move.id}`);
      const set = probeSet(move.name);
      const problem = validator.checkMove(set, move, {});
      if (banned || probePasses(validator, format, set, problem)) moves.push({ id: move.id, name: move.name, banned });
    }
    const items = [];
    for (const item of dex.items.all()) {
      if (!item.exists) continue;
      const banned = !!ruleTable.check(`item:${item.id}`);
      const set = probeSet(null, item.name);
      const problem = validator.checkItem(set, item, {});
      if (banned || probePasses(validator, format, set, problem)) items.push({ id: item.id, name: item.name, banned });
    }
    return { moves: moves.sort(byName), items: items.sort(byName) };
  } finally {
    validator.ruleTable = original;
  }
}

module.exports = { buildCatalog };
