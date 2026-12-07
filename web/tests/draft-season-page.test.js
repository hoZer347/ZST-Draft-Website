'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const LIVE_DRAFT = 1;
const PAST_DRAFT = 2;

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];
const DRAFTS = [
  { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'Running' },
  { id: PAST_DRAFT, leagueId: PAST_LEAGUE, league: 'ZST 4', state: 'Complete' },
];
const PLAYERS = [{ discordId: '1', username: 'live player', avatarUrl: null, isAdmin: false, source: 'discord' }];

function pick(pickNumber, teamId, name, tier) {
  return {
    pickNumber, teamId, pokemonEntryId: pickNumber, name, dexNumber: 1, sprite: name.toLowerCase(),
    tier, wasAutoPick: false, teraType: null, wasReroll: false, replaced: false, otherOptions: null,
  };
}

function team(id, coachName, avatarUrl = null) {
  return { id, name: coachName, coachName, coachId: `c${id}`, skipsRemaining: 0, avatarUrl };
}

function draftState(extra) {
  return {
    pickNumber: 1, totalPicks: 4, onClockTeamId: null, myTeamId: null, picksUntilMyTurn: null,
    isAdmin: true, ready: [], myReady: false, canReady: false, weeks: 8, scheduledWeeks: 8,
    pickTimerSeconds: 3600, secondsRemaining: null, tierRules: [], order: [], offered: [], onClock: [], skips: [],
    ...extra,
  };
}

const LIVE = draftState({
  id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, state: 'Running', current: true, onClockTeamId: 1,
  secondsRemaining: 600, onClock: [{ teamId: 1, position: 1, secondsRemaining: 600, offered: [] }], teams: [team(1, 'alice')], order: [1, 1],
  picks: [pick(1, 1, 'Gengar', 'A')],
});
const PAST = draftState({
  id: PAST_DRAFT, leagueId: PAST_LEAGUE, state: 'Complete', current: false,
  teams: [team(5, 'second'), team(4, 'first', 'https://avatar/first.png')], order: [4, 5, 5, 4],
  picks: [pick(1, 4, 'Mew', 'S'), pick(2, 5, 'Ditto', 'C')],
});

function answer(path) {
  const { pathname } = new URL(path, 'http://localhost');
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return LIVE;
  if (pathname === `/api/drafts/${PAST_DRAFT}`) return PAST;
  if (pathname === '/api/players') return PLAYERS;
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function draftPage() {
  const page = loadPage();
  const fetched = [];
  const requests = [];
  const auth = page.evaluate('Auth');
  auth.user = () => null;
  auth.authFetch = async (path, init = {}) => {
    fetched.push(new URL(path, 'http://localhost').pathname);
    requests.push(`${init.method ?? 'GET'} ${path}`);
    return { ok: true, status: 200, json: async () => answer(path) };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  return { page, fetched, requests, $: (id) => page.document.getElementById(id) };
}

// The season the address names, as a visitor typing its fragment; null for none.
async function visitSeason({ page }, name) {
  page.evaluate('el.app.hidden = false');
  page.history.navigate(name ? `#${name}` : '#');
  await settled();
}

const pickNames = ({ $ }) => $('picks').querySelectorAll('.pick-name').map((n) => n.textContent);
const pickClasses = ({ $ }) => $('picks').querySelectorAll('li').map((li) => li.className);
const roster = ({ $ }) => $('player-list').querySelectorAll('.player-name').map((n) => n.textContent);

test('the header has no season selector', async () => {
  const view = await draftPage();

  assert.equal(view.$('season-select'), null);
  assert.equal(view.$('season-pick'), null);
  assert.equal(view.page.document.querySelector('header').querySelectorAll('select').some((s) => s.id !== 'view-as'), false);
});

test('the current season shows the live draft with its controls', async () => {
  const view = await draftPage();

  assert.deepEqual(pickNames(view), ['Gengar']);
  assert.equal(view.$('turn').hidden, false);
  assert.equal(view.$('rollback').hidden, false);
  assert.deepEqual(roster(view), ['live player']);
});

test('a past season shows its picks, tiers and coaches', async () => {
  const view = await draftPage();

  await visitSeason(view, 'ZST 4');

  assert.deepEqual(pickNames(view), ['Ditto', 'Mew']);
  assert.deepEqual(pickClasses(view), ['pick tier-fill tier--C', 'pick tier-fill tier--S']);
  assert.deepEqual(roster(view), ['first', 'second']);
  assert.equal(view.$('player-list').querySelector('.player-avatar').src, 'https://avatar/first.png');
});

test('a past season is read-only', async () => {
  const view = await draftPage();

  await visitSeason(view, 'ZST 4');

  for (const id of ['turn', 'ready', 'play', 'rollback', 'abort', 'restore-season',
    'snapshot-season', 'sync-pokedex', 'copy-invite', 'add-dummy', 'draft-settings', 'on-clock-box'])
    assert.equal(view.$(id).hidden, true, id);
  assert.equal(view.$('timer').textContent, '–');
});

test('live updates leave a past season on screen', async () => {
  const view = await draftPage();
  await visitSeason(view, 'ZST 4');
  const liveFetches = view.fetched.length;

  await view.page.evaluate('refreshDraft()');
  await view.page.evaluate('loadPlayers()');

  assert.equal(view.fetched.length, liveFetches);
  assert.deepEqual(pickNames(view), ['Ditto', 'Mew']);
  assert.deepEqual(roster(view), ['first', 'second']);
});

test('going back to the current season restores the live draft', async () => {
  const view = await draftPage();
  await visitSeason(view, 'ZST 4');

  await visitSeason(view, null);

  assert.deepEqual(pickNames(view), ['Gengar']);
  assert.equal(view.$('rollback').hidden, false);
  assert.equal(view.$('turn').hidden, false);
  assert.deepEqual(roster(view), ['live player']);
});

test('an admin can make or delete any season, past ones included', async () => {
  const view = await draftPage();
  await visitSeason(view, 'ZST 4');

  assert.equal(view.$('new-season').hidden, false);
  assert.equal(view.$('delete-season').hidden, false);
});

async function deleteSeason(view, typed) {
  await visitSeason(view, 'ZST 4');
  view.page.evaluate(`globalThis.prompt = () => ${JSON.stringify(typed)}`);
  view.page.fire(view.$('delete-season'), 'click');
  await settled();
  return view.requests.filter((r) => r.startsWith('DELETE'));
}

test('Delete season deletes the chosen season once its name is typed', async () => {
  const deletes = await deleteSeason(await draftPage(), ' ZST 4 ');

  assert.deepEqual(deletes, [`DELETE /api/admin/seasons/${PAST_LEAGUE}?confirm=ZST%204`]);
});

test('Delete season starts again on the newest season', async () => {
  const view = await draftPage();
  await deleteSeason(view, 'ZST 4');

  assert.equal(view.page.evaluate('location.hash'), '');
});

test('Delete season does nothing when the typed name is wrong', async () => {
  const deletes = await deleteSeason(await draftPage(), 'ZST 5');

  assert.deepEqual(deletes, []);
});
