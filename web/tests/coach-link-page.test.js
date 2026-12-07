'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const PAST = String(PAST_LEAGUE);
const CURRENT = 'current';
const ALL = 'all';
const LIVE_DRAFT = 1;
const PAST_DRAFT = 2;
const PAST_NAME = 'ZST 4';
const ME = 'me';
const ALICE = 'alice-id';
const BOB = 'bob-id';
const LINK = '.coach-link';

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];
const DRAFTS = [
  { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'Running' },
  { id: PAST_DRAFT, leagueId: PAST_LEAGUE, league: 'ZST 4', state: 'Complete' },
];

function draftPick(pickNumber, teamId, name) {
  return {
    pickNumber, teamId, pokemonEntryId: pickNumber, name, dexNumber: 1, sprite: name.toLowerCase(),
    tier: 'A', wasAutoPick: false, teraType: null, wasReroll: false, replaced: false, otherOptions: null,
  };
}

function draftTeam(id, coachName, coachId) {
  return { id, name: coachName, coachName, coachId, skipsRemaining: 0, avatarUrl: null };
}

function draftState(extra) {
  return {
    pickNumber: 1, totalPicks: 4, onClockTeamId: null, myTeamId: null, picksUntilMyTurn: null,
    isAdmin: false, ready: [], myReady: false, canReady: false, weeks: 8, scheduledWeeks: 8,
    pickTimerSeconds: 3600, secondsRemaining: null, tierRules: [], order: [], offered: [], skips: [], onClock: [],
    ...extra,
  };
}

const LIVE_STATE = draftState({
  id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, state: 'Running', current: true, onClockTeamId: 1,
  secondsRemaining: 600, teams: [draftTeam(1, 'alice', ALICE), draftTeam(2, 'bob', BOB)], order: [1, 2],
  picks: [draftPick(1, 2, 'Gengar')],
  onClock: [
    { teamId: 1, position: 0, secondsRemaining: 600, offered: [] },
    { teamId: 2, position: 1, secondsRemaining: 600, offered: [] },
  ],
});
const PAST_STATE = draftState({
  id: PAST_DRAFT, leagueId: PAST_LEAGUE, state: 'Complete', current: false,
  teams: [draftTeam(4, 'alice', ALICE), draftTeam(5, 'bob', BOB)], order: [4, 5],
  picks: [draftPick(1, 4, 'Mew'), draftPick(2, 5, 'Ditto')],
});

const COUNTERS = [
  'activeTurns', 'playedTurns', 'teamTurns', 'gp', 'starts', 'finishes', 'k', 'd', 'allyKos',
  'selfKos', 'w', 'l', 'dealt', 'dealtDirect', 'dealtIndirect', 'dealtAllyDirect',
  'dealtAllyIndirect', 'taken', 'takenDirect', 'takenIndirect', 'takenSelf', 'recovered',
  'healed', 'healedEnemy', 'crits', 'startTurnTotal', 'startTurnGames',
];

function statRow(pokemon, season, trainer, coachId) {
  return {
    pokemon, dex: 1, sprite: pokemon.toLowerCase(), tier: 'A', tera: null, teamId: 1, mine: false,
    trainer, coachId, team: `Team ${trainer}`, seasonId: season.id, season: season.name,
    ...Object.fromEntries(COUNTERS.map((counter) => [counter, 0])),
  };
}

const STATS = [
  statRow('Pikachu', SEASONS[1], 'alice', ALICE),
  statRow('Gengar', SEASONS[0], 'bob', BOB),
];

const dstatMon = (name, trainer, coachId, leagueId) =>
  ({ name, sprite: name.toLowerCase(), dexNumber: 1, tier: 'A', trainer, coachId, leagueId, mine: false, times: 1 });
const drafter = (name, coachId, leagueId) =>
  ({ name, coachId, leagueId, avatarUrl: null, mine: false, turns: 3, medianSeconds: 60 });

function draftStats(leagueId) {
  return {
    leagueId, totalPicks: 4,
    pokemon: {
      instantPicks: [dstatMon('Mew', 'alice', ALICE, PAST_LEAGUE)],
      mostRejected: [],
      putMeInCoach: [dstatMon('Ditto', null, null, null)],
      undraftables: [],
    },
    tera: { mostPicked: [], mostRejected: [], pickRate: [] },
    drafters: [drafter('alice', ALICE, PAST_LEAGUE), drafter('bob', BOB, CURRENT_LEAGUE)],
  };
}

const schedule = (league) => ({
  myTeamId: null, weeks: 1,
  teams: [{ id: 1, coachId: ALICE, name: 'alice' }, { id: 2, coachId: BOB, name: 'bob' }],
  matches: [{
    id: league, week: 1, homeTeamId: 1, awayTeamId: 2, homeName: `alice ${league}`, awayName: `bob ${league}`,
    homeCoachId: ALICE, awayCoachId: BOB, mine: false, played: false,
  }],
});

const SCOREBOARD = {
  myTeamId: null,
  standings: [{ teamId: 1, discordId: ALICE, trainer: 'alice', avatarUrl: null, w: 1, l: 0, draws: 0, koDiff: 2, totalKos: 4 }],
  leaders: { presence: [{ teamId: 1, coachId: BOB, trainer: 'bob', pokemon: 'Mew', sprite: 'mew', tier: 'S', value: 0.5 }] },
};

const POWER = {
  rankings: [
    { coachId: ALICE, leagueId: PAST_LEAGUE, trainer: 'alice', power: 0.6, wins: 3, losses: 1, draws: 0, seasons: 1 },
    { coachId: BOB, leagueId: CURRENT_LEAGUE, trainer: 'bob', power: 0.4, wins: 1, losses: 3, draws: 0, seasons: 2 },
    { coachId: 'sub-id', leagueId: null, trainer: 'sub', power: 0.2, wins: 1, losses: 0, draws: 0, seasons: 1 },
  ],
};

const side = (seed, teamId, name, coachId) => ({ seed, teamId, name, coachId, avatar: null });
const PLAYOFFS = {
  myTeamId: null,
  rounds: [{
    round: 1, name: 'Final', slots: [{
      index: 0, bye: false, winnerTeamId: null,
      home: side(1, 1, 'alice', ALICE), away: side(2, 2, 'bob', BOB),
      games: [{ game: 1, matchId: 7, result: 'Pending' }],
    }],
  }],
};

const POOL = [
  { id: 1, name: 'Mew', sprite: 'mew', dexNumber: 151, tier: 'S', types: ['Psychic'], drafted: true, owner: 'bob', ownerTeamId: 5, ownerCoachId: BOB },
];

const REROLL = {
  state: 'Running', myTeamId: null, isAdmin: false, draftComplete: true, results: [],
  entries: [{ teamId: 4, seed: 1, coach: 'alice', coachId: ALICE, done: false }],
};

function answer(pathname, params) {
  const season = params.get('season');
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return LIVE_STATE;
  if (pathname === `/api/drafts/${PAST_DRAFT}`) return PAST_STATE;
  if (pathname === '/api/stats') return STATS;
  if (pathname === '/api/draft-stats') return draftStats(season === ALL ? null : Number(season ?? CURRENT_LEAGUE));
  if (pathname === '/api/power-rankings') return POWER;
  if (pathname === '/api/pool') return POOL;
  if (pathname === '/api/teams') return [{ discordId: ALICE, username: 'alice' }, { discordId: BOB, username: 'bob' }];
  if (/\/team$/.test(pathname)) return { mons: [] };
  const league = /^\/api\/leagues\/(\d+)\/(\w+)$/.exec(pathname);
  if (league?.[2] === 'schedule') return schedule(Number(league[1]));
  if (league?.[2] === 'scoreboard') return SCOREBOARD;
  if (league?.[2] === 'playoffs') return PLAYOFFS;
  if (league?.[2] === 'reroll') return REROLL;
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function leaguePage() {
  const page = loadPage();
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  const fetched = [];
  const auth = page.evaluate('Auth');
  auth.user = () => ({ discordId: ME, username: 'me' });
  auth.authFetch = async (path) => {
    const url = new URL(path, 'http://localhost');
    fetched.push(`${url.pathname}${url.search}`);
    return { ok: true, status: 200, json: async () => answer(url.pathname, url.searchParams) };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await page.evaluate('loadSeasons()');
  await settled();
  return { page, fetched, $: (id) => page.document.getElementById(id) };
}

// The season the address names, as a visitor typing its fragment.
async function visitSeason(view, name) {
  view.page.evaluate('el.app.hidden = false');
  view.page.history.navigate(`#${name}`);
  await settled();
}

async function choose(view, id, value) {
  const select = view.$(id);
  select.value = value;
  view.page.fire(select, 'change');
  await settled();
}

async function openView(view, name) {
  view.page.evaluate(`showView('${name}')`);
  await settled();
}

function linkNamed(root, name) {
  const link = root.querySelectorAll(LINK).find((node) => node.textContent === name);
  assert.ok(link, `no coach link named ${name}`);
  return link;
}

const teamPath = (coachId, season) =>
  `/api/players/${coachId}/team${season === CURRENT ? '' : `?season=${season}`}`;

async function follow(view, link, how = 'click') {
  view.fetched.length = 0;
  if (how === 'click') view.page.fire(link, 'click');
  else view.page.fire(link, 'keydown', { key: how });
  await settled();
}

function assertOpened(view, coachId, season) {
  assert.ok(view.fetched.includes(teamPath(coachId, season)), view.fetched.join(', '));
  assert.equal(view.page.evaluate('viewSeason'), season);
  assert.equal(view.$('team-page').hidden, false);
}

test('a coach link is a focusable link', async () => {
  const view = await leaguePage();
  await openView(view, 'scoreboard');
  const link = linkNamed(view.$('scoreboard-body'), 'alice');

  assert.equal(link.getAttribute('role'), 'link');
  assert.equal(link.tabIndex, 0);
});

test('Enter on a coach link opens the team, other keys do not', async () => {
  const view = await leaguePage();
  await openView(view, 'scoreboard');
  const link = linkNamed(view.$('scoreboard-body'), 'alice');

  await follow(view, link, ' x');
  assert.equal(view.$('team-page').hidden, true);

  await follow(view, link, 'Enter');
  assertOpened(view, ALICE, CURRENT);
});

test('opening a coach scrolls their roster row into view', async () => {
  const view = await leaguePage();
  await openView(view, 'scoreboard');
  await follow(view, linkNamed(view.$('scoreboard-body'), 'bob'));

  const active = view.$('team-player-list').querySelector('.active');
  assert.equal(active.dataset.coachId, BOB);
  assert.equal(active.scrolledIntoView?.inline, 'nearest');
});

test('Standings and leaders open the team in the URL season', async () => {
  const view = await leaguePage();
  await visitSeason(view, PAST_NAME);
  await openView(view, 'scoreboard');

  await follow(view, linkNamed(view.$('scoreboard-body'), 'alice'));
  assertOpened(view, ALICE, PAST);

  await openView(view, 'scoreboard');
  await follow(view, linkNamed(view.$('scoreboard-body'), 'bob'));
  assertOpened(view, BOB, PAST);
});

test('a schedule match opens either coach in the viewed season', async () => {
  const view = await leaguePage();
  await visitSeason(view, PAST_NAME);
  await openView(view, 'schedule');

  await follow(view, linkNamed(view.$('view-schedule'), `bob ${PAST_LEAGUE}`));
  assertOpened(view, BOB, PAST);
});

test('a playoff bracket name opens the team, and the series still opens by keyboard', async () => {
  const view = await leaguePage();
  await openView(view, 'playoffs');
  const sides = view.$('view-playoffs').querySelectorAll('.po-sides')[0];

  assert.notEqual(sides.tagName, 'BUTTON');
  assert.equal(sides.getAttribute('role'), 'button');
  assert.equal(sides.tabIndex, 0);

  await follow(view, linkNamed(sides, 'bob'));
  assertOpened(view, BOB, CURRENT);
});

test('a past draft\'s feed and roster open that season\'s teams', async () => {
  const view = await leaguePage();
  await visitSeason(view, PAST_NAME);

  await follow(view, linkNamed(view.$('view-draft'), 'bob'));
  assertOpened(view, BOB, PAST);

  const row = view.$('player-list').children.find((li) => li.textContent.includes('alice'));
  view.fetched.length = 0;
  view.page.fire(row, 'click');
  await settled();
  assertOpened(view, ALICE, PAST);
});

test('each on-clock name in the live draft opens that coach\'s current team', async () => {
  const view = await leaguePage();
  const names = view.$('on-clock').children;

  assert.deepEqual(names.map(n => n.textContent), ['alice', 'bob']);
  assert.ok(names.every(n => n.classList.contains('coach-link')));
  await follow(view, names[1]);
  assertOpened(view, BOB, CURRENT);
});

test('Stats rows open the trainer\'s team in that row\'s own season', async () => {
  const view = await leaguePage();
  await openView(view, 'stats');
  await choose(view, 'stats-filter-season', ALL);
  const combine = view.$('stats-filter-combine');
  combine.checked = false;
  view.page.fire(combine, 'change');
  await settled();

  await follow(view, linkNamed(view.$('view-stats'), 'alice'));
  assertOpened(view, ALICE, PAST);

  await openView(view, 'stats');
  await choose(view, 'stats-filter-season', ALL);
  await follow(view, linkNamed(view.$('view-stats'), 'bob'));
  assertOpened(view, BOB, CURRENT);
});

test('combined Stats rows have no trainer to link', async () => {
  const view = await leaguePage();
  await openView(view, 'stats');
  await choose(view, 'stats-filter-season', ALL);

  assert.equal(view.$('view-stats').querySelectorAll(LINK).length, 0);
});

test('Draft Stats over every season links each row to its own season', async () => {
  const view = await leaguePage();
  await openView(view, 'draftstats');
  await choose(view, 'draftstats-filter-season', ALL);
  const body = view.$('view-draftstats');

  assert.ok(!body.querySelectorAll(LINK).some((node) => node.textContent === 'Undrafted'));
  await follow(view, body.querySelectorAll('.dstat-drafter').find((node) => node.textContent === 'alice'));
  assertOpened(view, ALICE, PAST);

  await openView(view, 'draftstats');
  await choose(view, 'draftstats-filter-season', ALL);
  await follow(view, body.querySelectorAll('.dstat-name').find((node) => node.textContent === 'bob'));
  assertOpened(view, BOB, CURRENT);
});

test('Draft Stats for one season links to that season', async () => {
  const view = await leaguePage();
  await openView(view, 'draftstats');
  await choose(view, 'draftstats-filter-season', PAST);

  await follow(view, view.$('view-draftstats').querySelectorAll('.dstat-name').find((node) => node.textContent === 'bob'));
  assertOpened(view, BOB, PAST);
});

test('Power rankings open each coach\'s newest season', async () => {
  const view = await leaguePage();
  await openView(view, 'power');

  await follow(view, linkNamed(view.$('power-body'), 'alice'));
  assertOpened(view, ALICE, PAST);

  await openView(view, 'power');
  await follow(view, linkNamed(view.$('power-body'), 'bob'));
  assertOpened(view, BOB, CURRENT);
});

test('a substitute with no team of their own stays plain text in Power rankings', async () => {
  const view = await leaguePage();
  await openView(view, 'power');

  const body = view.$('power-body');
  assert.ok(body.querySelectorAll('.standings-name').some((node) => node.textContent === 'sub'));
  assert.ok(!body.querySelectorAll(LINK).some((node) => node.textContent === 'sub'));
});

test('a drafted mon\'s owner on the tier list opens their team in the URL season', async () => {
  const view = await leaguePage();
  await visitSeason(view, PAST_NAME);
  await openView(view, 'tierlist');

  await follow(view, linkNamed(view.$('view-tierlist'), 'bob'));
  assertOpened(view, BOB, PAST);
});

test('a reroll seed opens the coach in the URL season', async () => {
  const view = await leaguePage();
  await visitSeason(view, PAST_NAME);
  await openView(view, 'reroll');

  await follow(view, linkNamed(view.$('view-reroll'), 'alice'));
  assertOpened(view, ALICE, PAST);
});
