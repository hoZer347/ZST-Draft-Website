// Which archived site, if any, the URL fragment asks for (zst.loomhozer.ca#ZST 4).
//
// Loaded like season-logic.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/archive-logic.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  function decodedFragment(hash) {
    const raw = String(hash ?? '').replace(/^#/, '');
    try {
      return decodeURIComponent(raw).trim();
    } catch {
      return raw.trim();
    }
  }

  // The archive named by the fragment, matched case-insensitively, as { name, url },
  // or null for no fragment or one that names no archive.
  function archiveFor(hash, archives) {
    const wanted = decodedFragment(hash).toLowerCase();
    if (!wanted) return null;
    const name = Object.keys(archives ?? {}).find((n) => n.toLowerCase() === wanted);
    return name ? { name, url: archives[name] } : null;
  }

  return { archiveFor };
});
