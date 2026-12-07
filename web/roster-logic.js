// Pure, DOM-free pieces of the coach roster list: who you play next and which
// coach rows carry the you / next opponent marks.
//
// Loaded like season-logic.js: a plain <script> before app.js in the browser
// (exports land on globalThis), require()d by tests/roster-logic.test.js.
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (const k in api) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const MARK_ME = 'me';
  const MARK_NEXT = 'next';

  // The coach id of the opponent in the signed-in coach's earliest unplayed game of a
  // season's schedule (regular season or playoffs), or null.
  function nextOpponentId(schedule) {
    if (!schedule || schedule.myTeamId == null || !Array.isArray(schedule.matches)) return null;
    const next = schedule.matches
      .filter((m) => m.mine && !m.played)
      .sort((a, b) => (a.week - b.week) || (a.id - b.id))[0];
    if (!next) return null;
    const oppId = next.homeTeamId === schedule.myTeamId ? next.awayTeamId : next.homeTeamId;
    return (schedule.teams || []).find((t) => t.id === oppId)?.coachId ?? null;
  }

  // A roster row's mark: you when it is your row and you coach in its season, next
  // when it is your next opponent's, otherwise null.
  function rosterMark(coachId, { me, next }) {
    if (coachId == null) return null;
    if (me != null && coachId === me) return MARK_ME;
    if (next != null && coachId === next) return MARK_NEXT;
    return null;
  }

  return { MARK_ME, MARK_NEXT, nextOpponentId, rosterMark };
});
