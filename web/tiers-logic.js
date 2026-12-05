// Pure, DOM-free pieces of the admin Tiers tab.
//
// Loaded like season-logic.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/tiers-logic.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  // The value the API uses for a mon with no tier, and the short label shown for it.
  const UNTIERED = 'Untiered';
  const TIER_CHOICES = [
    { value: 'S', label: 'S' },
    { value: 'A', label: 'A' },
    { value: 'B', label: 'B' },
    { value: 'C', label: 'C' },
    { value: 'X', label: 'X' },
    { value: 'Z', label: 'Z' },
    { value: UNTIERED, label: '?' },
  ];
  // The tiers a drafted mon cannot be moved out to (it is in the pool for the season).
  const LOCKED_WHEN_DRAFTED = ['X', 'Z', UNTIERED];
  const POOL_TIERS = ['S', 'A', 'B', 'C'];

  const normalise = (text) => String(text ?? '').trim().toLowerCase();

  // Whether a lowercased name matches a search box value (blank matches all).
  function tiersMatches(lowerName, query) {
    const q = normalise(query);
    return q === '' || lowerName.includes(q);
  }

  // The tier-entry row class: only S/A/B/C are coloured, every other tier is neutral.
  function tiersRowClass(tier) {
    return `tiers-row tier-entry${POOL_TIERS.includes(tier) ? ` tier--${tier}` : ''}`;
  }

  // Whether the choice for `tier` is unavailable on this mon.
  function tiersChoiceDisabled(mon, tier) {
    return !!mon.drafted && LOCKED_WHEN_DRAFTED.includes(tier);
  }

  return { UNTIERED, TIER_CHOICES, LOCKED_WHEN_DRAFTED, POOL_TIERS, tiersMatches, tiersRowClass, tiersChoiceDisabled };
});
