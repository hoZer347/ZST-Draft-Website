'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const CURRENT_LEAGUE = 10;
const PAST_LEAGUE = 20;
const LIVE_DRAFT = 1;
const PAST_DRAFT = 2;
const SEASON = 'season-select';
const ME = 'me';
const OTHER = 'other';

const SEASONS = [
  { id: CURRENT_LEAGUE, name: 'ZST 5', current: true },
  { id: PAST_LEAGUE, name: 'ZST 4', current: false },
];
const DRAFTS = [
  { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, league: 'ZST 5', state: 'Running' },
  { id: PAST_DRAFT, leagueId: PAST_LEAGUE, league: 'ZST 4', state: 'Complete' },
];

const schedule = (league) => ({
  myTeamId: 1, weeks: 1, teams: [{ id: 1, coachId: ME, name: 'me' }, { id: 2, coachId: OTHER, name: `rival ${league}` }],
  matches: [{ id: league, week: 1, homeTeamId: 1, awayTeamId: 2, homeName: 'me', awayName: `rival ${league}`, mine: true, played: false }],
});

function answer(pathname, search) {
  if (pathname === '/api/seasons') return SEASONS;
  if (pathname === '/api/drafts') return DRAFTS;
  if (pathname === `/api/drafts/${LIVE_DRAFT}`) return { id: LIVE_DRAFT, leagueId: CURRENT_LEAGUE, teams: [], picks: [], order: [] };
  if (pathname === `/api/drafts/${PAST_DRAFT}`) return { id: PAST_DRAFT, leagueId: PAST_LEAGUE, teams: [], picks: [], order: [] };
  if (pathname === '/api/teams')
    return search ? [{ discordId: OTHER, username: 'past coach' }] : [{ discordId: ME, username: 'me' }];
  const sched = /^\/api\/leagues\/(\d+)\/schedule$/.exec(pathname);
  if (sched) return schedule(Number(sched[1]));
  if (/\/team$/.test(pathname)) return { mons: [] };
  if (/\/playoffs$/.test(pathname)) return { rounds: [] };
  if (/\/reroll$/.test(pathname)) return { state: 'NotStarted', entries: [], myTeamId: 1, isAdmin: false, draftComplete: false, results: [] };
  return [];
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

async function seasonPage() {
  const page = loadPage();
  page.evaluate("globalThis.getComputedStyle = () => ({ position: 'static' }); window.scrollTo = () => {}");
  const fetched = [];
  const auth = page.evaluate('Auth');
  auth.user = () => ({ discordId: ME, username: 'me' });
  auth.authFetch = async (path) => {
    const url = new URL(path, 'http://localhost');
    fetched.push(`${url.pathname}${url.search}`);
    return { ok: true, status: 200, json: async () => answer(url.pathname, url.search) };
  };
  await page.evaluate('resolveLeague()');
  await page.evaluate('hydrateDraft()');
  await settled();
  return { page, fetched, $: (id) => page.document.getElementById(id) };
}

async function chooseSeason({ page, $ }, value) {
  const select = $(SEASON);
  select.value = value;
  page.fire(select, 'change');
  await settled();
}

async function openView(view, name) {
  view.fetched.length = 0;
  view.page.evaluate(`showView('${name}')`);
  await settled();
  return view.fetched;
}

test('the season sits in the header, left of the title', () => {
  const page = loadPage();
  const header = page.document.querySelector('header');
  const left = header.querySelector('.header-left');

  assert.ok(left.querySelector(`#${SEASON}`));
  assert.ok(left.querySelector('#ready'));
  assert.equal(page.document.getElementById('draft-filter-season'), null);
});

test('a divider splits the seasonal tabs and the Teambuilder from the informational ones', () => {
  const page = loadPage();
  const [season, divider, info] = page.document.getElementById('tabs').children;
  const views = (group) => group.children.map((t) => t.dataset.view);

  assert.ok(season.classList.contains('tab-group--season'));
  assert.deepEqual(views(season), ['scoreboard', 'draft', 'teams', 'schedule', 'playoffs', 'reroll', 'ruleset', 'teambuilder']);
  assert.ok(divider.classList.contains('tab-divider'));
  assert.deepEqual(views(info), ['power', 'stats', 'draftstats', 'tierlist', 'tiershifts', 'tiers', 'advanced']);
});

test('the divider sits at the centre of the page', () => {
  const css = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8');
  const tabs = css.match(/^\.tabs \{([^}]*)\}/m)[1];

  assert.match(tabs, /grid-template-columns: 1fr auto 1fr;/);
  assert.match(css, /^\.tab-group--season \{ justify-content: flex-end; \}/m);
});

function mediaBlocks(css, width) {
  const opener = `@media (max-width: ${width}px) {`;
  const blocks = [];
  for (let start = css.indexOf(opener); start >= 0; start = css.indexOf(opener, start + 1)) {
    let depth = 0;
    for (let i = css.indexOf('{', start); i < css.length; i++) {
      if (css[i] === '{') depth++;
      else if (css[i] === '}' && --depth === 0) {
        blocks.push(css.slice(start, i));
        break;
      }
    }
  }
  return blocks;
}

const mediaBlock = (css, width, rule) => mediaBlocks(css, width).find((block) => block.includes(rule)) ?? '';

test('a narrow page stacks the title above the season, ready up and sign in row', () => {
  const css = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8');
  const narrow = mediaBlock(css, 920, 'header {');

  assert.match(narrow, /header \{[^}]*flex-wrap: wrap;/);
  assert.match(narrow, /h1 \{ flex: 1 1 100%; \}/);
  assert.match(narrow, /\.header-left, \.header-right, \.account \{ display: contents; \}/);
  assert.match(narrow, /\.tabs \{ order: 1; flex-basis: 100%; \}/);
});

test('on a phone the title shares its row with the hamburger', () => {
  const css = fs.readFileSync(path.join(__dirname, '..', 'style.css'), 'utf8');
  const phone = mediaBlock(css, 620, 'header {');

  assert.match(phone, /h1 \{ flex-basis: calc\(100% - 46px\);/);
  assert.match(phone, /\.tab-group \{ display: contents; \}/);
});

test('the season defaults to the current one', async () => {
  const view = await seasonPage();

  assert.equal(view.$(SEASON).value, 'current');
  assert.deepEqual(view.$(SEASON).querySelectorAll('option').map((o) => o.value), ['current', String(PAST_LEAGUE)]);
});

for (const [name, endpoint] of [['scoreboard', 'scoreboard'], ['schedule', 'schedule'], ['playoffs', 'playoffs'], ['reroll', 'reroll']]) {
  test(`the ${name} tab reads the chosen season`, async () => {
    const view = await seasonPage();
    assert.ok((await openView(view, name)).includes(`/api/leagues/${CURRENT_LEAGUE}/${endpoint}`));

    view.fetched.length = 0;
    await chooseSeason(view, String(PAST_LEAGUE));

    assert.ok(view.fetched.includes(`/api/leagues/${PAST_LEAGUE}/${endpoint}`), view.fetched.join(', '));
    assert.ok(!view.fetched.includes(`/api/leagues/${CURRENT_LEAGUE}/${endpoint}`));
  });
}

test('the Teams tab lists and opens the chosen season\'s rosters', async () => {
  const view = await seasonPage();
  await chooseSeason(view, String(PAST_LEAGUE));
  view.fetched.length = 0;

  await view.page.evaluate('openTeamsTab()');
  await settled();

  assert.ok(view.fetched.includes(`/api/teams?season=${PAST_LEAGUE}`));
  assert.ok(view.fetched.includes(`/api/players/${OTHER}/team?season=${PAST_LEAGUE}`), view.fetched.join(', '));
  assert.deepEqual(view.$('team-player-list').querySelectorAll('.player-name').map((n) => n.textContent), ['past coach']);
});

test('the current season\'s Teams tab opens your own roster', async () => {
  const view = await seasonPage();
  view.fetched.length = 0;

  await view.page.evaluate('openTeamsTab()');
  await settled();

  assert.ok(view.fetched.includes('/api/teams'));
  assert.ok(view.fetched.includes(`/api/players/${ME}/team`));
});

test('the teambuilder keeps the current season\'s matchups while a past one is viewed', async () => {
  const view = await seasonPage();
  await chooseSeason(view, String(PAST_LEAGUE));
  await openView(view, 'schedule');

  const matchups = await view.page.evaluate('warmMatchups()');

  assert.deepEqual(JSON.parse(JSON.stringify(matchups)), [{ w: 1, o: `rival ${CURRENT_LEAGUE}` }]);
});
