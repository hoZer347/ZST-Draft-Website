// Pure, DOM-free mapping between what the app shows (tab, season, team, playoff
// series) and the page URL, so each view gets its own browser history entry.
// The season is the URL fragment, by name (zst.loomhozer.ca#ZST 5); no fragment
// means the newest season. A fragment can instead name an archived site.
//
// Loaded like landing.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/nav-logic.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const PARAMS = { view: 'tab', team: 'team', series: 'series' };
  const SIGN_IN_AS = 'as';
  const FIELDS = ['view', 'season', 'team', 'series'];
  const RETIRED_PARAMS = ['season'];
  const VIEW = /^[a-z]+$/;
  const SERIES = /^\d+:\d+$/;

  const matching = (value, pattern) => (value != null && pattern.test(value) ? value : null);

  // The fragment as written, decoded (#ZST%205 and #ZST 5 alike), or '' for none.
  function decodedFragment(hash) {
    const raw = String(hash ?? '').replace(/^#/, '');
    try {
      return decodeURIComponent(raw).trim();
    } catch {
      return raw.trim();
    }
  }

  const sameName = (a, b) => a.toLowerCase() === b.toLowerCase();

  // The view a URL names. Anything malformed reads as absent: view null (the
  // remembered tab), season null (the newest), no team, no series.
  function navFromUrl(href) {
    const url = new URL(href);
    const q = url.searchParams;
    return {
      view: matching(q.get(PARAMS.view), VIEW),
      season: decodedFragment(url.hash) || null,
      team: q.get(PARAMS.team) || null,
      series: matching(q.get(PARAMS.series), SERIES),
    };
  }

  // The coach a ?as=<id> link should open the team page of: only when the link
  // names neither a tab nor a team, so a linked tab is not covered by the overlay.
  function teamToOpenAs(href) {
    const as = new URL(href).searchParams.get(SIGN_IN_AS);
    const named = navFromUrl(href);
    return as && named.view == null && named.team == null ? as : null;
  }

  // The path, query and fragment for a view: other parameters are kept, empty
  // fields are left out, and so is the fragment when no season is named.
  function navUrl(nav, href) {
    const url = new URL(href);
    for (const param of RETIRED_PARAMS) url.searchParams.delete(param);
    for (const [field, param] of Object.entries(PARAMS)) {
      if (nav[field] == null) url.searchParams.delete(param);
      else url.searchParams.set(param, nav[field]);
    }
    url.hash = nav.season ?? '';
    return url.pathname + url.search + url.hash;
  }

  function sameNav(a, b) {
    return !!a && !!b && FIELDS.every((field) => (a[field] ?? null) === (b[field] ?? null));
  }

  // The archived site a fragment names, matched case-insensitively, as { name, url },
  // or null for no fragment or one that names no archive.
  function archiveFor(hash, archives) {
    const wanted = decodedFragment(hash);
    if (!wanted) return null;
    const name = Object.keys(archives ?? {}).find((n) => sameName(n, wanted));
    return name ? { name, url: archives[name] } : null;
  }

  return { navFromUrl, teamToOpenAs, navUrl, sameNav, archiveFor };
});
