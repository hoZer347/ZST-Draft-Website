// Pure, DOM-free pieces of the Stats page's season and game filters.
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
  const ALL_FILTER = 'all';

  // What the Stats page shows on first load and after Reset.
  const DEFAULT_STATS_FILTER = Object.freeze({
    season: CURRENT_SEASON,
    regular: true,
    playoffs: false,
    tier: ALL_FILTER,
    trainer: ALL_FILTER,
    combine: true,
  });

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

  // The season a URL names from /api/seasons ({ id, name, current }), matched by
  // name case-insensitively, as { season, name }: season the current selection or
  // the league id, name the season's own spelling. No name, or one naming no
  // season, is the current season with no name.
  function seasonForName(name, seasons) {
    const wanted = String(name ?? '').trim().toLowerCase();
    const found = wanted ? (seasons ?? []).find((s) => s.name.toLowerCase() === wanted) : null;
    if (!found) return { season: CURRENT_SEASON, name: null };
    return { season: found.current ? CURRENT_SEASON : String(found.id), name: found.name };
  }

  // A season selection's name, as the URL names it, or null when it is unknown.
  function seasonNameOf(season, seasons) {
    const found = (seasons ?? []).find((s) => (season === CURRENT_SEASON ? s.current : String(s.id) === season));
    return found?.name ?? null;
  }

  // The draft a season selection shows, from /api/drafts (current season's first), or null.
  function draftForSeason(drafts, season) {
    return season === CURRENT_SEASON
      ? drafts[0] ?? null
      : drafts.find((d) => String(d.leagueId) === season) ?? null;
  }

  // An endpoint for one season selection: the server's default is the current season.
  function oneSeasonPath(base, season) {
    return season === CURRENT_SEASON ? base : `${base}?season=${encodeURIComponent(season)}`;
  }

  // The tier list's pool for a season selection.
  function poolPath(season) {
    return oneSeasonPath('/api/pool', season);
  }

  // The tier-shifts endpoint for a season selection.
  function tierShiftsPath(season) {
    return oneSeasonPath('/api/tier-shifts', season);
  }

  // The move and item bans for a season selection.
  function bansPath(season) {
    return oneSeasonPath('/api/admin/bans', season);
  }

  // One move or item's ban edit in a season selection.
  function banPath(kind, id, season) {
    return oneSeasonPath(`/api/admin/bans/${encodeURIComponent(kind)}/${encodeURIComponent(id)}`, season);
  }

  // The admin tier editor's pokédex for a season selection.
  function pokedexPath(season) {
    return oneSeasonPath('/api/admin/pokedex', season);
  }

  // One mon's tier edit in a season selection.
  function pokedexEntryPath(id, season) {
    return oneSeasonPath(`/api/admin/pokedex/${encodeURIComponent(id)}`, season);
  }

  // The league a season selection shows: the current one, or the past season's own id.
  function seasonLeagueId(season, currentLeagueId) {
    return season === CURRENT_SEASON ? currentLeagueId : Number(season);
  }

  // The season selection a league's rows belong to: the current one for the
  // current league (or no league), else the league's own id.
  function seasonOfLeague(leagueId, currentLeagueId) {
    return leagueId == null || leagueId === currentLeagueId ? CURRENT_SEASON : String(leagueId);
  }

  // The season a row opens its coach's team in: the selection itself, or for
  // All seasons the row's own league.
  function rowSeason(selection, rowLeagueId, currentLeagueId) {
    return selection === ALL_SEASONS ? seasonOfLeague(rowLeagueId, currentLeagueId) : selection;
  }

  // The teams (coach id and name) of a season selection.
  function teamsPath(season) {
    return oneSeasonPath('/api/teams', season);
  }

  // One coach's roster in a season selection.
  function teamPath(discordId, season) {
    return oneSeasonPath(`/api/players/${encodeURIComponent(discordId)}/team`, season);
  }

  // The stats endpoint for a season selection, regular-season and playoff games
  // each in or out. The server's defaults (current season, both in) need no parameters.
  function statsPath({ season, regular, playoffs }) {
    const q = new URLSearchParams();
    if (season !== CURRENT_SEASON) q.set('season', season);
    if (!regular) q.set('regular', 'false');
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

  const SUMMED_COUNTERS = [
    'activeTurns', 'playedTurns', 'teamTurns', 'gp', 'starts', 'finishes', 'k', 'd', 'allyKos',
    'selfKos', 'w', 'l', 'dealt', 'dealtDirect', 'dealtIndirect', 'dealtAllyDirect',
    'dealtAllyIndirect', 'taken', 'takenDirect', 'takenIndirect', 'takenSelf', 'recovered',
    'healed', 'healedEnemy', 'crits', 'startTurnTotal', 'startTurnGames',
  ];

  // Playoff stages, null for a season that hasn't settled one, so never summed as zero.
  const HONOUR_COUNTERS = ['playoffApps', 'finalsApps', 'championships'];

  // Position of a season in the newest-first list; a season missing from it counts as oldest.
  function seasonRank(id, newestFirstIds) {
    const i = newestFirstIds.indexOf(id);
    return i < 0 ? newestFirstIds.length : i;
  }

  // One row per Pokemon: counters summed over every instance, playoff stages summed over
  // the seasons that settle them (each stage's others in `unsettled`), the best place with
  // the seasons it came in, the other fields from the newest season's row except the most
  // recent tier (currentTier), no trainer or team, and the seasons it was used in, oldest first.
  function combineByPokemon(rows, newestFirstIds) {
    const groups = new Map();
    for (const row of rows) {
      const key = String(row.pokemon).toLowerCase();
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push(row);
    }
    return [...groups.values()].map((group) => {
      const newest = group.reduce((best, row) =>
        seasonRank(row.seasonId, newestFirstIds) < seasonRank(best.seasonId, newestFirstIds) ? row : best);
      const seasons = new Map();
      for (const row of group)
        if (!seasons.has(row.seasonId)) seasons.set(row.seasonId, { id: row.seasonId, name: row.season });
      const combined = { ...newest, unsettled: {} };
      for (const counter of SUMMED_COUNTERS)
        combined[counter] = group.reduce((sum, row) => sum + (row[counter] ?? 0), 0);
      const byAge = (a, b) => seasonRank(b.id, newestFirstIds) - seasonRank(a.id, newestFirstIds);
      const season = (row) => seasons.get(row.seasonId);
      for (const counter of HONOUR_COUNTERS) {
        const settled = group.filter((row) => row[counter] != null);
        combined[counter] = settled.length ? settled.reduce((sum, row) => sum + row[counter], 0) : null;
        combined.unsettled[counter] = group.filter((row) => row[counter] == null).map(season).sort(byAge);
      }
      const placed = group.filter((row) => row.place != null);
      combined.place = placed.length ? Math.min(...placed.map((row) => row.place)) : null;
      combined.placeSeasons = placed.filter((row) => row.place === combined.place).map(season).sort(byAge);
      combined.placeCounts = placed.reduce((counts, row) => ({ ...counts, [row.place]: (counts[row.place] ?? 0) + 1 }), {});
      combined.unsettled.place = group.filter((row) => row.place == null).map(season).sort(byAge);
      return {
        ...combined,
        tier: newest.currentTier ?? newest.tier,
        trainer: null,
        team: null,
        teamId: null,
        mine: group.some((row) => row.mine),
        seasons: [...seasons.values()].sort(byAge),
      };
    });
  }

  // A season name split into its league prefix and number ("ZST 4" is "ZST" and "4").
  const NUMBERED_SEASON = /^(.*\S)\s+(\d+)$/;

  // The Season cell's text: every season a combined row spans, a run of one league's
  // seasons naming the league once ("ZST 1, 2, 4"), else the row's own.
  function seasonLabel(row) {
    if (!row.seasons) return row.season;
    let prefix = null;
    return row.seasons.map((s) => {
      const match = NUMBERED_SEASON.exec(s.name);
      if (match && match[1] === prefix) return match[2];
      prefix = match ? match[1] : null;
      return s.name;
    }).join(', ');
  }

  // Larger for a newer season; a combined row sorts by its newest season, an unknown one last.
  function seasonSortValue(row, newestFirstIds) {
    const ids = row.seasons ? row.seasons.map((s) => s.id) : [row.seasonId];
    const known = ids.map((id) => newestFirstIds.indexOf(id)).filter((i) => i >= 0);
    return known.length ? newestFirstIds.length - Math.min(...known) : 0;
  }

  // The cache key for one season and choice of games.
  function statsKey({ season, regular, playoffs }) {
    return `${season}|${regular ? 'regular' : ''}|${playoffs ? 'playoffs' : ''}`;
  }

  // The average first turn on the field over the games a mon entered, or null when it
  // never entered one. Summed totals keep it exact across seasons and when combined.
  function startTurnAverage({ startTurnTotal, startTurnGames }) {
    return startTurnGames > 0 ? startTurnTotal / startTurnGames : null;
  }

  const ORDINAL_SUFFIXES = { one: 'st', two: 'nd', few: 'rd', other: 'th' };
  const ORDINALS = new Intl.PluralRules('en-GB', { type: 'ordinal' });

  function ordinal(n) {
    return `${n}${ORDINAL_SUFFIXES[ORDINALS.select(n)]}`;
  }

  // A playoff stage's cell: the count, "+" when a season it spans hasn't settled it,
  // and a dash when none has.
  function honourText(row, key) {
    if (row[key] == null) return null;
    return row.unsettled?.[key]?.length ? `${row[key]}+` : `${row[key]}`;
  }

  // The seasons a cell's value leaves out, for its tooltip.
  function unsettledNote(row, key) {
    const seasons = row.unsettled ? row.unsettled[key] : row[key] == null ? [{ name: row.season }] : [];
    return seasons.length ? `Not settled or not recorded: ${seasonLabel({ seasons })}` : '';
  }

  // The best regular-season place, with the seasons it came in once combined.
  function placeText(row) {
    if (row.place == null) return null;
    return row.placeSeasons ? `${ordinal(row.place)} (${seasonLabel({ seasons: row.placeSeasons })})` : ordinal(row.place);
  }

  // How many seasons a row finished in each place: a season row counts its own place once.
  function placeCounts(row) {
    if (row.placeCounts) return row.placeCounts;
    return row.place == null ? {} : { [row.place]: 1 };
  }

  // The season a row first reached its best place.
  function firstBestSeason(row) {
    return row.placeSeasons ? row.placeSeasons[0].id : row.seasonId;
  }

  // Best first, for two placed rows: the better best place, then more seasons in each place
  // from that one down, then the one that reached its best place in an earlier season.
  function comparePlacement(a, b, newestFirstIds) {
    if (a.place !== b.place) return a.place - b.place;
    const [aCounts, bCounts] = [placeCounts(a), placeCounts(b)];
    const worst = Math.max(...Object.keys(aCounts).map(Number), ...Object.keys(bCounts).map(Number));
    for (let place = a.place; place <= worst; place++) {
      const more = (bCounts[place] ?? 0) - (aCounts[place] ?? 0);
      if (more) return more;
    }
    return seasonRank(firstBestSeason(b), newestFirstIds) - seasonRank(firstBestSeason(a), newestFirstIds);
  }

  // Whether a choice of games has any to show.
  function anyGames({ regular, playoffs }) {
    return regular || playoffs;
  }

  return {
    CURRENT_SEASON, ALL_SEASONS, DEFAULT_STATS_FILTER, seasonOptions, seasonForName, seasonNameOf, draftForSeason, poolPath, tierShiftsPath, bansPath, banPath, pokedexPath, pokedexEntryPath, seasonLeagueId, seasonOfLeague, rowSeason, teamsPath, teamPath, statsPath, draftStatsPath,
    statsKey, anyGames, combineByPokemon, seasonLabel, seasonSortValue, startTurnAverage, ordinal, honourText, unsettledNote, placeText, comparePlacement,
  };
});
