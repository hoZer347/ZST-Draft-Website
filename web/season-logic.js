// Pure, DOM-free pieces of the Stats page's season and playoff filters.
//
// Loaded like playoff-logic.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/season-logic.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const CURRENT_SEASON = 'current';
  const ALL_SEASONS = 'all';

  // The selector's options from /api/seasons (current first, then older seasons
  // newest first): the current season, each past one, then every season combined.
  function seasonOptions(seasons) {
    const current = seasons.find((s) => s.current);
    const past = seasons.filter((s) => !s.current);
    return [
      ...(current ? [{ value: CURRENT_SEASON, label: `Current (${current.name})` }] : []),
      ...past.map((s) => ({ value: String(s.id), label: s.name })),
      { value: ALL_SEASONS, label: 'All' },
    ];
  }

  // The stats endpoint for a season selection, playoff games in or out. The
  // defaults (current season, playoffs in) need no parameters.
  function statsPath(season, playoffs) {
    const q = new URLSearchParams();
    if (season !== CURRENT_SEASON) q.set('season', season);
    if (!playoffs) q.set('playoffs', 'false');
    const qs = q.toString();
    return qs ? `/api/stats?${qs}` : '/api/stats';
  }

  // The draft-stats endpoint for a season selection; the current season needs no parameter.
  function draftStatsPath(season) {
    return season === CURRENT_SEASON
      ? '/api/draft-stats'
      : `/api/draft-stats?${new URLSearchParams({ season })}`;
  }

  const SUMMED_COUNTERS = [
    'activeTurns', 'playedTurns', 'teamTurns', 'gp', 'starts', 'finishes', 'k', 'd', 'allyKos',
    'selfKos', 'w', 'l', 'dealt', 'dealtDirect', 'dealtIndirect', 'dealtAllyDirect',
    'dealtAllyIndirect', 'taken', 'takenDirect', 'takenIndirect', 'takenSelf', 'recovered',
    'healed', 'healedEnemy', 'crits',
  ];

  // Position of a season in the newest-first list; a season missing from it counts as oldest.
  function seasonRank(id, newestFirstIds) {
    const i = newestFirstIds.indexOf(id);
    return i < 0 ? newestFirstIds.length : i;
  }

  // One row per Pokemon: counters summed over every instance, the other fields from the
  // newest season's row, no trainer or team, and the seasons it was used in, oldest first.
  function combineByPokemon(rows, newestFirstIds) {
    const groups = new Map();
    for (const row of rows) {
      const key = String(row.pokemon).toLowerCase();
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push(row);
    }
    return [...groups.values()].map((group) => {
      const newest = group.reduce((best, row) =>
        seasonRank(row.seasonId, newestFirstIds) < seasonRank(best.seasonId, newestFirstIds) ? row : best);
      const seasons = new Map();
      for (const row of group)
        if (!seasons.has(row.seasonId)) seasons.set(row.seasonId, { id: row.seasonId, name: row.season });
      const combined = { ...newest };
      for (const counter of SUMMED_COUNTERS)
        combined[counter] = group.reduce((sum, row) => sum + (row[counter] ?? 0), 0);
      return {
        ...combined,
        trainer: null,
        team: null,
        teamId: null,
        mine: group.some((row) => row.mine),
        seasons: [...seasons.values()].sort((a, b) =>
          seasonRank(b.id, newestFirstIds) - seasonRank(a.id, newestFirstIds)),
      };
    });
  }

  // The Season cell's text: every season a combined row spans, else the row's own.
  function seasonLabel(row) {
    return row.seasons ? row.seasons.map((s) => s.name).join(', ') : row.season;
  }

  // Larger for a newer season; a combined row sorts by its newest season, an unknown one last.
  function seasonSortValue(row, newestFirstIds) {
    const ids = row.seasons ? row.seasons.map((s) => s.id) : [row.seasonId];
    const known = ids.map((id) => newestFirstIds.indexOf(id)).filter((i) => i >= 0);
    return known.length ? newestFirstIds.length - Math.min(...known) : 0;
  }

  // The cache key for one season and playoff choice.
  function statsKey(season, playoffs) {
    return `${season}|${playoffs ? 'playoffs' : 'regular'}`;
  }

  return {
    CURRENT_SEASON, ALL_SEASONS, seasonOptions, statsPath, draftStatsPath, statsKey,
    combineByPokemon, seasonLabel, seasonSortValue,
  };
});
