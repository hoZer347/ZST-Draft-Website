// Pure, DOM-free pieces of the admin Tiering tab.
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
    { value: 'X', label: 'X' },
    { value: 'S', label: 'S' },
    { value: 'A', label: 'A' },
    { value: 'B', label: 'B' },
    { value: 'C', label: 'C' },
    { value: 'Z', label: 'Z' },
    { value: UNTIERED, label: '?' },
  ];
  // The tiers a drafted mon cannot be moved out to (it is in the pool for the season).
  const LOCKED_WHEN_DRAFTED = ['X', 'Z', UNTIERED];
  const POOL_TIERS = ['S', 'A', 'B', 'C'];

  // A name or search entry folded for matching: lowercase letters and digits only,
  // so case, accents, spaces and punctuation never decide a match.
  function tiersSearchKey(text) {
    return String(text ?? '').normalize('NFD').toLowerCase().replace(/[^a-z0-9]/g, '');
  }

  // The comma separated entries of a search box value, folded, with empty ones dropped.
  function tiersSearchTerms(query) {
    return String(query ?? '').split(',').map(tiersSearchKey).filter((t) => t !== '');
  }

  // Whether a folded name contains any of the terms (no terms matches all).
  function tiersMatches(key, terms) {
    return terms.length === 0 || terms.some((t) => key.includes(t));
  }

  // Whether a tier is among the picked ones (none picked matches all).
  function tiersTierMatches(tier, picked) {
    return picked.size === 0 || picked.has(tier);
  }

  // The tier-entry row class: only S/A/B/C are coloured, every other tier is neutral.
  function tiersRowClass(tier) {
    return `tiers-row tier-entry${POOL_TIERS.includes(tier) ? ` tier--${tier}` : ''}`;
  }

  // Whether the choice for `tier` is unavailable on this mon: every choice of a frozen
  // (imported) season, and a drafted mon's way out of S/A/B/C.
  function tiersChoiceDisabled(mon, tier) {
    return !!mon.frozen || (!!mon.drafted && LOCKED_WHEN_DRAFTED.includes(tier));
  }

  return { UNTIERED, TIER_CHOICES, LOCKED_WHEN_DRAFTED, POOL_TIERS, tiersSearchKey, tiersSearchTerms, tiersMatches, tiersTierMatches, tiersRowClass, tiersChoiceDisabled };
});
