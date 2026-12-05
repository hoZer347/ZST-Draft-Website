// Pure, DOM-free pieces of the Draft Stats speed card: the duration text and the order.
//
// Loaded like season-logic.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/draft-speed-logic.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const MINUTE = 60;
  const HOUR = 60 * MINUTE;
  const DAY = 24 * HOUR;

  const pad = (n) => String(n).padStart(2, '0');

  // "45s", "12m", "2h 05m", "1d 03h": the two largest units, rounded to the smaller.
  function turnDuration(seconds) {
    const s = Math.max(0, Math.round(seconds));
    if (s < MINUTE) return `${s}s`;
    const minutes = Math.round(s / MINUTE);
    if (minutes < HOUR / MINUTE) return `${minutes}m`;
    if (minutes < DAY / MINUTE) return `${Math.floor(minutes / (HOUR / MINUTE))}h ${pad(minutes % (HOUR / MINUTE))}m`;
    const hours = Math.round(s / HOUR);
    return `${Math.floor(hours / (DAY / HOUR))}d ${pad(hours % (DAY / HOUR))}h`;
  }

  // The server sends fastest first; slowest first is the same ranking reversed.
  function drafterOrder(drafters, slowestFirst) {
    const ranked = (drafters || []).map((d, i) => ({ ...d, rank: i + 1 }));
    return slowestFirst ? ranked.reverse() : ranked;
  }

  return { turnDuration, drafterOrder };
});
