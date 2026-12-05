// Pure, DOM-free mapping between what the app shows (tab, season, team, playoff
// series) and the page URL, so each view gets its own browser history entry.
//
// Loaded like landing.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/nav-logic.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const CURRENT = 'current';
  const PARAMS = { view: 'tab', season: 'season', team: 'team', series: 'series' };
  const VIEW = /^[a-z]+$/;
  const SEASON = /^\d+$/;
  const SERIES = /^\d+:\d+$/;

  const matching = (value, pattern) => (value != null && pattern.test(value) ? value : null);

  // The view a URL names. Anything malformed reads as absent: view null (the
  // remembered tab), the current season, no team, no series.
  function navFromUrl(href) {
    const q = new URL(href).searchParams;
    return {
      view: matching(q.get(PARAMS.view), VIEW),
      season: matching(q.get(PARAMS.season), SEASON) ?? CURRENT,
      team: q.get(PARAMS.team) || null,
      series: matching(q.get(PARAMS.series), SERIES),
    };
  }

  // The path, query and fragment for a view: other parameters and the fragment
  // (zst.loomhozer.ca#ZST 4) are kept, the current season and empty fields are left out.
  function navUrl(nav, href) {
    const url = new URL(href);
    const values = { ...nav, season: nav.season === CURRENT ? null : nav.season };
    for (const [field, param] of Object.entries(PARAMS)) {
      if (values[field] == null) url.searchParams.delete(param);
      else url.searchParams.set(param, values[field]);
    }
    return url.pathname + url.search + url.hash;
  }

  function sameNav(a, b) {
    return !!a && !!b && Object.keys(PARAMS).every((field) => (a[field] ?? null) === (b[field] ?? null));
  }

  return { navFromUrl, navUrl, sameNav };
});
