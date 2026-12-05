// Pure, DOM-free check of whether the header tabs have wrapped onto more than one row.
//
// Loaded like column-order.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/tab-layout.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  // True when the tabs' offsetTops hold more than one distinct value, i.e. a row break.
  function tabsWrap(tops) {
    return new Set(tops).size > 1;
  }

  return { tabsWrap };
});
