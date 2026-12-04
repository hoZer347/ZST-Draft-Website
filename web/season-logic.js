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

  // The cache key for one season and playoff choice.
  function statsKey(season, playoffs) {
    return `${season}|${playoffs ? 'playoffs' : 'regular'}`;
  }

  return { CURRENT_SEASON, ALL_SEASONS, seasonOptions, statsPath, draftStatsPath, statsKey };
});
