// Pure, DOM-free reordering of a table's movable columns, used by the Stats page.
//
// Loaded like season-logic.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/column-order.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  // The order with `key` moved into slot `slot` of the original order: before the
  // key in that slot, or last when the slot is the order's length.
  function moveColumn(order, key, slot) {
    const from = order.indexOf(key);
    if (from < 0) return order.slice();
    const rest = order.filter((k) => k !== key);
    const to = slot > from ? slot - 1 : slot;
    rest.splice(Math.max(0, Math.min(to, rest.length)), 0, key);
    return rest;
  }

  // The slot a dragged header drops into: how many header centres lie left of x.
  function dropSlot(centres, x) {
    return centres.filter((centre) => centre < x).length;
  }

  // The columns in the chosen order; one the order doesn't name goes last, in its own order.
  function orderColumns(columns, order) {
    const rank = (column) => {
      const i = order.indexOf(column.key);
      return i < 0 ? order.length : i;
    };
    return columns.slice().sort((a, b) => rank(a) - rank(b));
  }

  return { moveColumn, dropSlot, orderColumns };
});
