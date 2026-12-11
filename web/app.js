/* App shell. Handles the Discord session and shows the signed-in view.
   Everything past sign-in is a blank slate, build the app on top of this. */

const $ = (id) => document.getElementById(id);
const el = {
  signin: $('signin'), signinError: $('signin-error'), app: $('app'),
  account: $('account'), avatar: $('avatar'), username: $('username'),
  viewAs: $('view-as'), stopViewAs: $('stop-view-as'),
  signinPlayer: $('signin-player'), logout: $('logout'),
  inviteNote: $('invite-note'), browseVisitor: $('browse-visitor'),
  copyInvite: $('copy-invite'), copyInviteMsg: $('copy-invite-msg'),
  tabs: $('tabs'), ready: $('ready'), playerList: $('player-list'), addDummy: $('add-dummy'),
  readyAllDummies: $('ready-all-dummies'),
  navToggle: $('nav-toggle'), navBackdrop: $('nav-backdrop'),
  // draft
  onClock: $('on-clock'), onClockBox: $('on-clock-box'), pickNo: $('pick-no'), timer: $('timer'),
  turnCountdown: $('turn-countdown'), upNext: $('up-next'),
  play: $('play'), rollback: $('rollback'), abort: $('abort'), simSeason: $('sim-season'),
  syncPokedex: $('sync-pokedex'), syncPokedexMsg: $('sync-pokedex-msg'),
  snapshotSeason: $('snapshot-season'), newSeason: $('new-season'), deleteSeason: $('delete-season'), restoreSeason: $('restore-season'), restoreFile: $('restore-file'),
  simRandomSeason: $('sim-random-season'), simRandom16: $('sim-random-16'),
  simBattles: $('sim-battles'), simBattlesLabel: $('sim-battles-label'),
  demoTeams: $('demo-teams'), demoTeamsLabel: $('demo-teams-label'),
  banner: $('state-banner'),
  turn: $('turn'), turnCards: $('turn-cards'), draftError: $('draft-error'), picks: $('picks'),
  // pre-start settings (admin)
  draftSettings: $('draft-settings'), setWeeks: $('set-weeks'), setTimeout: $('set-timeout'), weeksHint: $('weeks-hint'),
  devSignin: $('dev-signin'), devSigninSelect: $('dev-signin-select'),
  // team page
  teamPage: $('team-page'), teamBody: $('team-body'), teamBanner: $('team-banner'), teamCustoms: $('team-customs'), teamRoster: $('team-roster'), teamPlayerList: $('team-player-list'),
  // tier list
  tlSearch: $('tl-search'), tlTiers: $('tl-tiers'), tlType1: $('tl-type1'), tlType2: $('tl-type2'), tlRoles: $('tl-roles'),
  tlAvailable: $('tl-available'), tlClear: $('tl-clear'), tlCount: $('tl-count'), tlBody: $('tl-body'),
  tlFilters: $('tl-filters'), tlFilterOpen: $('tl-filter-open'), tlDone: $('tl-done'),
  // tiers editor (admin)
  tiersSearch: $('tiers-search'), tiersFilter: $('tiers-filter'), tiersList: $('tiers-list'),
  tiersModes: $('tiers-mode'), bansBody: $('bans-body'),
  // schedule
  schedScroll: $('sched-scroll'), schedFilterbar: $('sched-filterbar'), schedMine: $('sched-mine'),
  poBracket: $('po-bracket'), poSeries: $('po-series'), poBar: $('po-bar'), poRevealAll: $('po-reveal-all'),
};

// ── session ────────────────────────────────────────────────────────────

// Show the sign-in card. Reached deliberately now (the Sign in button, an invite
// link, or a failed visitor pass), never as the wall in front of the league.
function signedOut() {
  el.signin.hidden = false;
  if (el.inviteNote) el.inviteNote.hidden = !Auth.storedInvite();
  el.app.hidden = true;
  el.tabs.hidden = true;
  el.ready.hidden = true;
  el.account.hidden = true;
  el.navToggle.hidden = true;
  setNav(false); // ensure the mobile drawer isn't left open across sign-out
  // Drop the identity itself, not just the container. Leaving it would show
  // the previous user's portrait for a frame on the next sign-in.
  el.avatar.hidden = true;
  el.avatar.removeAttribute('src');
  el.username.textContent = '';
  closeTeam();
  teardownDraft();
  resetStats(); // drop cached stats so a re-login reloads them
  scoreboardData = null; // and the scoreboard cache
  powerData = null;
  resetDraftStats(); // and the draft-analytics cache
  resetTierList();
  resetTierShifts();
  resetTiers(); // and the admin tier editor's rows
  loadDevSignin(); // (localhost) repopulate the dev "Sign in as" picker
}

async function signedIn() {
  const user = Auth.user();
  el.signin.hidden = true;
  el.app.hidden = false;
  el.tabs.hidden = false;
  el.account.hidden = false;
  el.navToggle.hidden = false; // reveal the hamburger (mobile CSS decides if it shows)
  el.username.textContent = user.username;

  // A visitor is signed in as nobody: everything admin- or coach-gated is already
  // off (the server resolves all of it from an identity this token doesn't carry),
  // so the only thing left is to swap Sign out for Sign in.
  const visitor = Auth.isVisitor();
  document.body.classList.toggle('visitor', visitor);
  if (el.signinPlayer) el.signinPlayer.hidden = !visitor;
  if (el.logout) el.logout.hidden = visitor;
  // Not every Discord account has an avatar, and this element survives a
  // sign-out, so the empty case has to clear it rather than leave the last one.
  el.avatar.onerror = () => { el.avatar.hidden = true; el.avatar.removeAttribute('src'); };
  if (user.avatarUrl) { el.avatar.src = user.avatarUrl; el.avatar.hidden = false; }
  else { el.avatar.hidden = true; el.avatar.removeAttribute('src'); }

  renderImpersonation(user);
  syncAdminTabs();
  loadPlayers();

  // Land on the tab you were last on (persisted by showView). landOnSavedTab awaits
  // resolveLeague FIRST, it sets leagueId, which the schedule / scoreboard /
  // draft-stats tabs need, so a refresh on those tabs loads instead of failing.
  // resolveLeague is only a single quick fetch, so we land directly on the cached tab
  // with no draft-tab flash. No redirects: the draft tab is just the default until
  // you've navigated somewhere the first time. A link (or a reload) naming a tab,
  // season, team or series opens that instead, without adding a history entry.
  const linked = navFromUrl(location.href);
  await landOnSavedTab({
    init: async () => {
      await resolveLeague();
      await showUrlSeason(linked.season);
    },
    show: showView,
    saved: () => pickSavedTab(linked.view, viewExists, pickSavedTab(readActiveTab(), viewExists)),
    viewExists,
  });
  await restoreNav(linked);

  // Now that we've landed, hydrate the draft tab (state + roster + realtime) in the
  // background. It only fills the draft view, so it never delays the tab we're on.
  hydrateDraft();
  // Mark your next opponent in the roster lists.
  refreshNextMatchup();
}

function viewExists(name) {
  return !!document.getElementById(`view-${name}`);
}

// The tab name persisted by showView (or null in private mode / first visit).
function readActiveTab() {
  try { return localStorage.getItem('activeTab'); } catch { return null; }
}

// Which nav tab wears the active highlight. Tracked apart from showView so the team
// overlay (opened by the Teams tab or a roster click) can
// light up the Teams tab while it's open, then hand the highlight back to the
// underlying view's tab when it closes.
let currentView = readActiveTab() || 'draft';
function setActiveTab(name) {
  for (const t of document.querySelectorAll('.tab')) t.classList.toggle('active', t.dataset.view === name);
}

// ── history ────────────────────────────────────────────────────────────────
// Each view the user opens (a tab, a team, a playoff series) is a browser history
// entry, so Back and Forward step through them instead of leaving the site.
// recordNav runs only where the user navigates; restoreNav replays an entry
// through the same functions without recording one.

function currentNav() {
  const teamOpen = !el.teamPage.hidden;
  return {
    view: teamOpen ? 'teams' : currentView,
    season: viewSeasonName,
    team: teamOpen ? teamPageId : null,
    series: !teamOpen && currentView === 'playoffs' && el.poSeries.open ? playoffsOpen : null,
  };
}

// A new entry for what is now on screen, unless it already is the current one.
// `replace` rewrites the current entry instead: a season pick, a corrected link.
let restoringNav = 0;
function recordNav({ replace = false } = {}) {
  if (el.app.hidden || (restoringNav && !replace)) return;
  const nav = currentNav();
  if (!replace && sameNav(history.state?.nav, nav)) return;
  const url = navUrl(nav, location.href);
  if (replace) history.replaceState({ nav }, '', url);
  else history.pushState({ nav }, '', url);
}

// Shows an entry's view. Its season goes first, as the team and series it names
// belong to that season. A view that no longer resolves (an admin tab for a
// non-admin, a team page with no teams) is written back as what is shown.
async function restoreNav(nav) {
  restoringNav++;
  try {
    await showNav(nav);
  } finally {
    restoringNav--;
  }
  recordNav({ replace: true });
}

async function showNav(nav) {
  if (el.poSeries.open && !nav.series) el.poSeries.close();
  await showUrlSeason(nav.season);
  const view = nav.view === 'teams' || viewExists(nav.view) ? nav.view : currentView;
  if (view === 'teams') {
    if (!nav.team) await openTeamsTab();
    else if (nav.team !== teamPageId || el.teamPage.hidden) openTeam(nav.team);
  } else if (view !== currentView || !el.teamPage.hidden) {
    showView(view);
  }
  if (nav.series && currentView === 'playoffs' && el.teamPage.hidden) openSeriesWhenShown(nav.series);
}

// The season a URL names, shown in place of the one on screen. A name no season
// has shows the current season and is written back without one by restoreNav.
// Without the season list the screen stays put and the address keeps the name,
// so a reload can try again.
async function showUrlSeason(name) {
  let seasons;
  try {
    seasons = await ensureSeasons();
  } catch {
    viewSeasonName = name;
    return;
  }
  const { season, name: known } = seasonForName(name, seasons);
  viewSeasonName = known;
  if (season === viewSeason) return;
  if (!el.teamPage.hidden) closeTeam();
  showSeason(season, known);
}

// Back, Forward and a fragment typed into the address bar. A fragment change
// fires popstate and then hashchange for the same address: only the first one
// restores.
let urlEventHref = null;
function followUrl(e) {
  if (el.app.hidden || archiveFor(location.hash, window.DRAFT_CONFIG.archives)) return;
  if (e.type === 'hashchange' && urlEventHref === location.href) return;
  urlEventHref = location.href;
  restoreNav(e.state?.nav ?? navFromUrl(location.href));
}
window.addEventListener('popstate', followUrl);
window.addEventListener('hashchange', followUrl);

// Admin-only "view as a dummy coach" control. Shows the picker for a real admin;
// once viewing as someone, swaps to a "back to admin" button instead.
async function renderImpersonation(user) {
  // Defensive: a cached HTML/JS mismatch (missing #view-as) must not throw and
  // break sign-in, the impersonation controls are simply absent then.
  syncAdminTabs();
  if (!user || !el.viewAs || !el.stopViewAs) return;
  if (Auth.isVisitor()) { el.viewAs.hidden = true; el.stopViewAs.hidden = true; return; }
  const impersonating = !!Auth.impersonator();
  el.stopViewAs.hidden = !impersonating;
  const canPick = !impersonating && !!user.isAdmin;
  el.viewAs.hidden = !canPick;
  if (!canPick) return;
  try {
    const dummies = await Auth.loadDummies();
    el.viewAs.replaceChildren(
      new Option('View as…', ''),
      ...dummies.map((d) => new Option(d.username, d.discordId)),
    );
    el.viewAs.hidden = dummies.length === 0;
  } catch { el.viewAs.hidden = true; }
}

// ── players ──────────────────────────────────────────────────────────────
// The league roster down the left: real Discord users merged with the fixed
// dummy coaches. Each row's right-hand tag shows the coach's ready status.

async function loadPlayers() {
  const list = el.playerList;
  if (!list || viewingPastSeason()) return;
  // Only show the placeholder on a cold load. On a refresh (a broadcast, a
  // deletion) keep the existing rows visible until the new data swaps in, so
  // repeated refreshes don't flash "Loading…".
  if (!list.querySelector('.player')) list.innerHTML = '<li class="muted">Loading…</li>';

  let players;
  try {
    const res = await Auth.authFetch('/api/players');
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    players = await res.json();
  } catch (e) {
    list.innerHTML = '';
    const li = document.createElement('li');
    li.className = 'muted';
    li.textContent = `Couldn't load players, ${e.message}`;
    list.appendChild(li);
    return;
  }
  if (viewingPastSeason()) return;

  if (!players.length) {
    list.innerHTML = '<li class="muted">No players yet.</li>';
    return;
  }

  // Removing a player deletes an account, so the control is admin-only and the
  // server enforces the same, this just hides a button that would 403.
  const me = Auth.user();
  const canRemove = !!me?.isAdmin;

  list.replaceChildren(...players.map((p) => {
    const { li, avatar, name } = coachRow(p.discordId, p.username, p.avatarUrl, viewSeason);

    // The right-hand tag reports ready status. Readied-up coaches show a green
    // "ready" from the latest draft state. Before the draft starts an admin can
    // click it to ready / un-ready that account (dummy or real player), so a test
    // roster can be filled without logging in as each. The element is always
    // present so it holds the grid column and keeps the remove button far-right.
    const readied = !!draft?.ready?.includes(p.discordId);
    const adminSetup = !!me?.isAdmin && draft?.state === 'NotStarted';
    const tag = document.createElement(adminSetup ? 'button' : 'span');
    tag.className = 'player-ready' + (readied ? ' is-ready' : '');
    if (adminSetup) {
      tag.classList.add('player-ready-toggle');
      tag.textContent = readied ? 'ready' : 'ready up';
      tag.title = readied ? `Un-ready ${p.username}` : `Ready up ${p.username}`;
      tag.onclick = (e) => { e.stopPropagation(); toggleReady(p.discordId, readied); };
    } else if (readied) {
      tag.textContent = 'ready';
    }

    li.append(avatar, name, tag);

    // Never yourself, the server rejects self-removal and it would strand
    // your session.
    if (canRemove && p.discordId !== me.discordId) {
      const rm = document.createElement('button');
      rm.className = 'player-remove';
      rm.textContent = '×';
      rm.title = `Remove ${p.username}`;
      rm.setAttribute('aria-label', `Remove ${p.username}`);
      // Don't let the remove click bubble up and open the team page.
      rm.onclick = (e) => { e.stopPropagation(); removePlayer(p, li); };
      li.append(rm);
    }
    return li;
  }));
  paintRosterMarks();
}

// One roster row's avatar and name. textContent, not innerHTML: usernames come
// from Discord and must not be interpreted as markup.
function playerRow(avatarUrl, username) {
  const li = document.createElement('li');
  li.className = 'player';
  const avatar = document.createElement('img');
  avatar.className = 'player-avatar';
  avatar.alt = '';
  if (avatarUrl) avatar.src = avatarUrl;
  else avatar.classList.add('player-avatar--blank');
  avatar.onerror = () => { avatar.removeAttribute('src'); avatar.classList.add('player-avatar--blank'); };
  const name = document.createElement('span');
  name.className = 'player-name';
  name.textContent = username;
  return { li, avatar, name };
}

// A coach's roster row, opening their team in a season. Every roster list (the
// Draft tab's and the Teams tab's) builds its rows here, so they share the marks.
function coachRow(coachId, username, avatarUrl, season) {
  const row = playerRow(avatarUrl, username);
  row.li.dataset.coachId = coachId;
  opensCoachTeam(row.li, coachId, season);
  const mark = document.createElement('span');
  mark.className = 'player-mark';
  mark.setAttribute('role', 'img');
  mark.hidden = true;
  const cell = document.createElement('span');
  cell.className = 'player-cell';
  cell.append(row.name, mark);
  return { li: row.li, avatar: row.avatar, name: cell };
}

const ROSTER_MARK_LABELS = { [MARK_ME]: 'You', [MARK_NEXT]: 'Next opponent' };

// Your id when you coach one of these teams, else null.
function meAmong(coachIds) {
  const me = Auth.user()?.discordId;
  return me != null && coachIds.includes(me) ? me : null;
}

// Puts the you and next opponent marks on every roster row: you only in a season
// you coach in, your next opponent only in the current season.
function paintRosterMarks() {
  const next = viewingPastSeason() ? null : nextMatchupId;
  const lists = [
    [el.playerList, meAmong((draft?.teams ?? []).map((t) => t.coachId))],
    [el.teamPlayerList, meAmong((teamRosterTeams ?? []).map((t) => t.discordId))],
  ];
  for (const [list, me] of lists) {
    for (const row of list?.querySelectorAll('.player') ?? []) {
      const kind = rosterMark(row.dataset.coachId, { me, next });
      const mark = row.querySelector('.player-mark');
      row.classList.toggle('player--me', kind === MARK_ME);
      row.classList.toggle('player--next', kind === MARK_NEXT);
      mark.hidden = kind == null;
      mark.className = kind ? `player-mark player-mark--${kind}` : 'player-mark';
      const label = kind ? ROSTER_MARK_LABELS[kind] : null;
      if (label) { mark.title = label; mark.setAttribute('aria-label', label); }
      else { mark.removeAttribute('title'); mark.removeAttribute('aria-label'); }
    }
  }
}

// A past season's coaches, in draft order, read-only.
function renderSeasonCoaches(s) {
  const firstSlot = (t) => {
    const i = s.order.indexOf(t.id);
    return i < 0 ? s.order.length : i;
  };
  const teams = [...s.teams].sort((a, b) => firstSlot(a) - firstSlot(b));
  el.playerList.replaceChildren(...teams.map((t) => {
    const { li, avatar, name } = coachRow(t.coachId, t.coachName, t.avatarUrl, viewSeason);
    const tag = document.createElement('span');
    tag.className = 'player-ready';
    li.append(avatar, name, tag);
    return li;
  }));
  paintRosterMarks();
}

// Admin (pre-start): ready or un-ready an account on its behalf. Lets an admin
// fill a test roster with dummies and players without logging in as each.
async function toggleReady(discordId, currentlyReady) {
  try {
    const res = await Auth.authFetch(
      `/api/admin/drafts/${draftId}/participants/${encodeURIComponent(discordId)}`,
      { method: currentlyReady ? 'DELETE' : 'POST' },
    );
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    await refreshDraft();
    loadPlayers();
  } catch (e) {
    showDraftError(`Could not change ready state, ${e.message}`);
  }
}

// A dummy is a synthetic test profile: its id isn't an all-digit Discord snowflake.
const isDummyPlayer = (p) => !/^\d+$/.test(p.discordId || '');

async function removePlayer(p, li) {
  // Real accounts are a destructive delete (ends their sessions), so confirm those.
  // Dummies are throwaway test profiles, so remove them with no prompt.
  if (!isDummyPlayer(p) &&
      !confirm(`Remove ${p.username}? This deletes their account and ends every session.`)) return;

  // Drop the row now instead of refetching the whole roster. The server's
  // playersChanged broadcast reconciles every client (including this one) once.
  if (li) li.remove();
  try {
    const res = await Auth.authFetch(`/api/players/${encodeURIComponent(p.discordId)}`, { method: 'DELETE' });
    if (!res.ok) {
      const msg = res.status === 403 ? 'Only admins can remove players' : `Failed (${res.status})`;
      throw new Error(msg);
    }
  } catch (e) {
    showDraftError(`Couldn't remove ${p.username}: ${e.message}`);
    loadPlayers(); // restore the row we optimistically removed
  }
}

// ── team page ──────────────────────────────────────────────────────────
// Clicking a name in the roster opens a full-cover page of that player's
// drafted team, each mon with its types, abilities and base stats.

const STAT_ROWS = [['HP', 'hp'], ['Atk', 'atk'], ['Def', 'def'], ['SpA', 'spAtk'], ['SpD', 'spDef'], ['Spe', 'speed']];

let teamPageId = null; // discordId of the team currently open
let teamData = null; // the open team's payload, kept so the nicknames toggle can re-render it
let teamCanEdit = false;
if (el.teamCustoms) {
  el.teamCustoms.checked = monCustomsOn();
  el.teamCustoms.onchange = () => {
    setMonCustomsOn(el.teamCustoms.checked);
    if (teamData) renderTeam(teamData, teamCanEdit);
  };
}

// Coaches with a team in the viewed season, for the team page's roster. Cached while
// the page is open (switching teams reuses it) and dropped on close so a reopen picks
// up any roster change.
let teamRosterTeams = null;

// Your next opponent's coach id in the current season, or null. Marked in
// every roster list (paintRosterMarks).
let nextMatchupId = null;

async function loadTeamRoster() {
  if (teamRosterTeams) return teamRosterTeams;
  const season = viewSeason;
  let teams = [];
  try {
    const res = await Auth.authFetch(teamsPath(season));
    if (res.ok) teams = await res.json();
  } catch { /* an empty roster */ }
  if (season === viewSeason) teamRosterTeams = teams;
  return teams;
}

// The roster beside the team page: one row per coach with a team in the viewed
// season, the one shown highlighted.
async function renderTeamRoster(activeId) {
  const list = el.teamPlayerList;
  if (!list) return;
  const season = viewSeason;
  const teams = await loadTeamRoster();
  if (season !== viewSeason || el.teamPage.hidden) return;
  list.replaceChildren(...teams.map((t) => {
    const { li, avatar, name } = coachRow(t.discordId, t.username, t.avatarUrl, season);
    const active = t.discordId === activeId;
    li.classList.toggle('active', active);
    if (active) li.setAttribute('aria-current', 'true');
    li.append(avatar, name);
    return li;
  }));
  el.teamRoster.hidden = teams.length === 0;
  paintRosterMarks();
  list.querySelector('.active')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
}

// The Teams tab opens your own roster in the viewed season. Without one (a visitor,
// or a season you sat out) it opens the season's first team and the roster takes
// you anywhere from there.
async function openTeamsTab() {
  teamRosterTeams = null; // the season may have changed since the roster was loaded
  const teams = await loadTeamRoster();
  const me = Auth.user()?.discordId;
  const target = teams.find((t) => t.discordId === me) ?? teams[0];
  if (target) { openTeam(target.discordId); return; }

  // Nobody has a roster yet. Say so, rather than letting the click do nothing.
  teamPageId = null;
  hideTeamBanner();
  el.teamBody.replaceChildren(muted('No teams yet, they appear once a draft has started.'));
  el.teamPage.hidden = false;
  document.body.classList.add('team-open');
  setActiveTab('teams');
  syncHeaderHeight();
  renderTeamRoster(null);
}

async function refreshNextMatchup() {
  nextMatchupId = null;
  if (leagueId != null) {
    let data = currentSchedule;
    if (!data) {
      try {
        const res = await Auth.authFetch(`/api/leagues/${leagueId}/schedule`);
        if (res.ok) data = currentSchedule = await res.json();
      } catch { /* leave it unset */ }
    }
    nextMatchupId = nextOpponentId(data);
  }
  paintRosterMarks();
}

// The league the Current season selection shows.
const currentLeagueId = () => statsSeasons?.find((s) => s.current)?.id ?? leagueId;

// Opens a coach's team in a season, switching the site to that season first when
// the click came from another one.
function openCoachTeam(coachId, season) {
  if (el.poSeries.open) el.poSeries.close(); // the series dialog is modal, over the team page
  if (season !== viewSeason) {
    if (!el.teamPage.hidden) closeTeam();
    showSeason(season);
  }
  return openTeam(coachId);
}

// Opens a coach's team in a season when the element is clicked or Entered.
function opensCoachTeam(node, coachId, season) {
  node.tabIndex = 0;
  const open = () => {
    openCoachTeam(coachId, season);
    recordNav();
  };
  node.onclick = (e) => {
    e.stopPropagation();
    open();
  };
  node.onkeydown = (e) => {
    if (e.key !== 'Enter') return;
    e.stopPropagation();
    e.preventDefault();
    open();
  };
  return node;
}

// Makes a rendered coach name a link to that coach's team in a season. Without a
// coach or season the name stays plain text.
function linkCoach(node, coachId, season) {
  if (coachId == null || season == null) return node;
  node.classList.add('coach-link');
  node.setAttribute('role', 'link');
  return opensCoachTeam(node, coachId, season);
}

// Undoes linkCoach on an element that outlives its render.
function unlinkCoach(node) {
  node.classList.remove('coach-link');
  node.removeAttribute('tabindex');
  node.removeAttribute('role');
  node.onclick = null;
  node.onkeydown = null;
  return node;
}

async function openTeam(discordId) {
  teamPageId = discordId;
  hideTeamBanner();
  el.teamBody.replaceChildren(Object.assign(document.createElement('p'), { className: 'muted', textContent: 'Loading…' }));
  el.teamPage.hidden = false;
  // Lift the header above the overlay and slot the overlay beneath it, so the nav
  // stays clickable (there's no Back button; you leave via the tabs or Escape).
  document.body.classList.add('team-open');
  setActiveTab('teams'); // the Teams tab wears the highlight while a team is open
  syncHeaderHeight();
  renderTeamRoster(discordId); // fire-and-forget: the roster loads alongside the team
  try {
    const res = await Auth.authFetch(teamPath(discordId, viewSeason));
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const data = await res.json();
    if (teamPageId !== discordId) return; // another team took the page
    const me = Auth.user();
    teamCanEdit = me?.discordId === data.discordId || !!me?.isAdmin;
    teamData = data;
    renderTeamBanner(el.teamBanner, data, {
      canEdit: teamCanEdit,
      season: viewSeason,
    });
    renderTeam(data, teamCanEdit);
  } catch (e) {
    el.teamBody.replaceChildren(Object.assign(document.createElement('p'), { className: 'muted', textContent: `Couldn't load team, ${e.message}` }));
  }
}

function hideTeamBanner() {
  el.teamBanner.hidden = true;
  el.teamBanner.replaceChildren();
}

function closeTeam() {
  if (!el.teamPage) return;
  hideTeamBanner();
  document.body.classList.remove('team-open');
  setActiveTab(currentView); // hand the highlight back to the view underneath
  el.teamPage.hidden = true;
  el.teamBody.replaceChildren();
  el.teamPlayerList.replaceChildren();
  el.teamRoster.hidden = true;
  teamRosterTeams = null; // refetch on next open so a roster change shows up
  teamPageId = null;
  teamData = null;
}

// pickMvp lives in pool-logic.js (loaded before this file) so it can be
// unit-tested headlessly; it's a global here.

function renderTeam(data, canEdit = false) {
  if (!data.mons.length) {
    el.teamBody.replaceChildren(Object.assign(document.createElement('p'), {
      className: 'muted', textContent: 'No mons drafted yet.',
    }));
    return;
  }
  const all = [...data.mons, ...(data.replaced ?? [])];
  // Presence needs the team's total battle turns as its denominator.
  for (const m of all) if (m.stats) m.stats.teamTurns = data.teamTurns ?? 0;

  // Highlight the team MVP from the battle stats (if any games are logged).
  const mvp = pickMvp(all);
  for (const m of all) m.__mvp = m === mvp;

  // Blocks read in DRAFT ORDER: by tier (S, A, B, C) then the order each was
  // picked. The server already sorts the mons this way, but sort defensively so the
  // order never depends on payload quirks. The two columns are filled as contiguous
  // halves, so each reads in order and the two together continue the same run; when
  // they no longer fit side by side the second wraps under the first (see .tm-col),
  // giving a single SABC draft-order stack.
  const tierRank = { S: 0, A: 1, B: 2, C: 3 };
  const sorted = all.sort((a, b) =>
    (tierRank[a.tier] ?? 9) - (tierRank[b.tier] ?? 9) || (a.pickNumber ?? 0) - (b.pickNumber ?? 0));
  const half = Math.ceil(sorted.length / 2);
  const left = sorted.slice(0, half);
  const right = sorted.slice(half);

  const col = (mons) => {
    const c = document.createElement('div');
    c.className = 'tm-col';
    c.append(...mons.map((m) => monCard(m, { canEdit })));
    return c;
  };
  el.teamBody.replaceChildren(col(left), col(right));
}

function monCard(m, { canEdit = false } = {}) {
  const card = document.createElement('div');
  card.className = `tm-card tm--${m.tier}` + (m.__mvp ? ' mvp' : '') + (m.replaced ? ' tm-card--replaced' : '');

  const top = document.createElement('div');
  top.className = 'tm-top';

  const img = document.createElement('img');
  img.className = 'tm-sprite';
  img.alt = '';
  img.loading = 'lazy';
  applySprite(img, m);

  const name = document.createElement('div');
  name.className = 'tm-name';
  const nameText = document.createElement('span');
  nameText.className = 'tm-name-text';
  nameText.textContent = m.name;
  name.append(nameText);
  const badge = document.createElement('span');
  badge.className = `tier-badge tier-badge--${m.tier}`;
  badge.textContent = m.tier;
  name.append(' ', badge);
  // Team MVP badge (highest KO differential, per pickMvp).
  if (m.__mvp) {
    const mvp = document.createElement('span');
    mvp.className = 'mvp-badge';
    mvp.textContent = '★ MVP';
    mvp.title = `Team MVP, ${m.stats.k}/${m.stats.d} KO/faint (${m.stats.k - m.stats.d >= 0 ? '+' : ''}${m.stats.k - m.stats.d})`;
    name.append(' ', mvp);
  }
  // C-tier mons were drafted with a Tera type, show it on the team page as the
  // same round type-symbol icon the pick feed uses.
  if (m.teraType) name.append(' ', teraIcon(m.teraType));
  const battle = m.stats && m.stats.gp > 0 ? battlePanel(m.stats) : null;
  // The reroll mark heads the battle panel when there is one, keeping the name row short.
  if (m.wasReroll || m.replaced) {
    const reroll = document.createElement('span');
    reroll.className = 'auto';
    reroll.textContent = m.replaced ? 'rerolled out' : 'reroll';
    if (battle) battle.querySelector('.tm-battle-head').append(reroll);
    else name.append(' ', reroll);
  }

  const types = document.createElement('div');
  types.className = 'tm-types';
  for (const t of [m.type1, m.type2]) {
    if (!t) continue;
    const chip = document.createElement('span');
    chip.className = `type-chip type--${t.toLowerCase()}`;
    chip.textContent = t;
    types.append(chip);
  }

  const abils = document.createElement('div');
  abils.className = 'tm-abilities';
  abils.textContent = [m.ability1, m.ability2, m.hiddenAbility].filter(Boolean).join(' · ');

  const bst = document.createElement('div');
  bst.className = 'tm-bst';
  const bstNum = document.createElement('span');
  bstNum.className = 'tm-bst-num';
  bstNum.textContent = m.bst;
  const bstLabel = document.createElement('span');
  bstLabel.className = 'tm-bst-label';
  bstLabel.textContent = 'BST';
  bst.append(bstNum, bstLabel);

  top.append(img, name, types, bst, abils);

  const stats = document.createElement('div');
  stats.className = 'tm-stats';
  for (const [label, key] of STAT_ROWS) {
    const row = document.createElement('div');
    row.className = 'tm-stat';
    const l = document.createElement('span');
    l.className = 'tm-stat-label';
    l.textContent = label;
    const v = document.createElement('span');
    v.className = 'tm-stat-val';
    v.textContent = m[key];
    const bar = document.createElement('span');
    bar.className = 'tm-bar';
    const fill = document.createElement('span');
    fill.className = `tm-bar-fill ${statClass(m[key])}`;
    // 200 is a generous cap for a base stat; anything higher just pins full.
    fill.style.width = `${Math.min(100, Math.round((m[key] / 200) * 100))}%`;
    bar.append(fill);
    row.append(l, v, bar);
    stats.append(row);
  }

  const main = document.createElement('div');
  main.className = 'tm-main';
  main.append(top, stats);

  card.append(main);
  // Battle stats scraped from the season's replays, down the right side.
  if (battle) card.append(battle);
  decorateMonCard(card, m, canEdit);
  return card;
}

// The right-hand battle-stats panel on a team-page mon card. Four rows:
// W/L (+ win rate), KOs/Faints/(+/-), damage ratio, and presence.
function battlePanel(s) {
  const b = document.createElement('div');
  b.className = 'tm-battle';

  const head = document.createElement('div');
  head.className = 'tm-battle-head';
  head.append(`${s.gp} ${s.gp === 1 ? 'game' : 'games'}`);
  b.append(head);

  const row = (label, ...parts) => {
    const r = document.createElement('div');
    r.className = 'tm-brow';
    const l = document.createElement('span');
    l.className = 'tm-brow-l';
    l.textContent = label;
    r.append(l);
    for (const p of parts) {
      const v = document.createElement('span');
      v.className = 'tm-brow-v';
      if (p && typeof p === 'object') { v.textContent = p.text; if (p.cls) v.classList.add(p.cls); }
      else v.textContent = p;
      r.append(v);
    }
    return r;
  };
  const sign = (n) => (n >= 0 ? `+${n}` : `${n}`);
  const wr = s.w + s.l > 0 ? Math.round((100 * s.w) / (s.w + s.l)) : 0;
  const diff = s.k - s.d;
  const ratio = ((s.dealt + 1) / (s.taken + 1)).toFixed(2); // (dealt+1)/(taken+1) smoothing, no infinity
  const presence = s.teamTurns > 0 ? `${Math.round((100 * s.activeTurns) / s.teamTurns)}%` : '–';
  const startTurnAvg = startTurnAverage(s);

  b.append(
    row('W / L', `${s.w} – ${s.l}`, { text: `${wr}%`, cls: 'tm-brow-sub' }),
    row('KO / Faint', `${s.k} / ${s.d}`, { text: sign(diff), cls: diff >= 0 ? 'good' : 'bad' }),
    row('Dmg ratio', { text: ratio, cls: s.dealt >= s.taken ? 'good' : 'bad' }),
    row('Overall Presence', presence),
    row('Start Turn Avg', startTurnAvg == null ? DASH : startTurnAvg.toFixed(1)),
  );
  return b;
}

// Green ≥100, red ≤75, amber in between.
const statClass = (v) => (v >= 100 ? 'stat--hi' : v <= 75 ? 'stat--lo' : 'stat--mid');

// ── draft ──────────────────────────────────────────────────────────────
// Snake draft. Each turn the coach on the clock opens a tier, is offered a
// random sample of that tier's remaining pool (S 3 / A 4 / B 5 / C 7), and
// picks one. The server is authoritative for all of it, the UI only enables
// controls it expects to succeed and re-reads state after every change.

const TIERS = ['S', 'A', 'B', 'C']; // index === the tier ordinal the API wants

let draftId = null;
let leagueId = null;   // the draft's league, the schedule tab hangs off this
let draft = null;      // last state from the server
let myTeamId = null;   // which team (if any) this user coaches in this draft
let clockTimers = [];  // { node, deadline } per coach on the clock, deadline in wall-clock ms
let pollTimer = null;
let conn = null;
let seasonDrafts = [];              // /api/drafts, the current season's first
let viewSeason = CURRENT_SEASON;    // the season the URL names
let viewSeasonName = null;          // its name in the URL, null when the URL names none
let seasonRequest = 0;
const viewingPastSeason = () => viewSeason !== CURRENT_SEASON;
// The league the seasonal tabs show; leagueId stays the current season's.
const viewLeagueId = () => seasonLeagueId(viewSeason, leagueId);

// Teams are identified by their coach, not a separate team name.
const coachIdOf = (id) => draft?.teams.find((t) => t.Id === id || t.id === id)?.coachId ?? null;
const teamName = (id) => {
  const t = draft?.teams.find((t) => t.Id === id || t.id === id);
  return t?.coachName ?? `Team ${id}`;
};

// Set an <img>'s sprite, walking the shared fallback chain (spriteChain, in
// sprite.js) on each load error so no mon ever ends up a broken icon: primary
// sprite → real Serebii mega art → PokeAPI by dex → gen-5 base form. See sprite.js
// for the ordering and why the chain is always non-empty.
function applySprite(img, mon) {
  const chain = spriteChain(mon);
  let i = 1; // chain[0] is the primary, set below; onerror advances through the rest
  img.onerror = () => { if (i < chain.length) img.src = chain[i++]; else img.onerror = null; };
  img.src = chain[0];
}

function monImg(mon) {
  const img = document.createElement('img');
  img.className = 'mon-img';
  img.alt = '';
  img.loading = 'lazy';
  applySprite(img, mon);
  return img;
}

// A small type-coloured pill for a C-tier pick's Tera type, e.g. "Tera Grass".
// Only C-tier options/picks carry a teraType; everything else passes null here.
function teraTag(teraType) {
  const s = document.createElement('span');
  s.className = `type-chip tera type--${teraType.toLowerCase()}`;
  s.textContent = `Tera ${teraType}`;
  return s;
}

// A Tera type shown as its round type-symbol icon (baked into web/type-icons/).
// Used in the pick feed (the pick's own Tera and the passed column) and the team
// preview; the pill teraTag stays on the live option cards.
function teraIcon(teraType) {
  const img = document.createElement('img');
  // Colour is baked into the recoloured PNG (a coloured glyph on transparency),
  // so no type-- CSS tint is needed here.
  img.className = 'tera-icon';
  img.src = `type-icons/${teraType.toLowerCase()}.png`;
  img.width = 18;
  img.height = 18;
  img.alt = `Tera ${teraType}`;
  img.title = `Tera ${teraType}`;
  img.loading = 'lazy';
  return img;
}

const showDraftError = (msg) => { el.draftError.textContent = msg || ''; el.draftError.hidden = !msg; };

// Resolve which draft/league we're in (a single quick fetch), setting draftId +
// leagueId. Kept SEPARATE from the heavier hydrate below so it can finish before we
// land on a tab: the schedule / scoreboard / draft-stats tabs read leagueId, so it
// must be set before they render, but we don't want to wait on the draft state or
// the realtime connection just to show a tab.
async function resolveLeague() {
  teardownDraft();
  draftId = null;
  leagueId = null;
  try {
    const res = await Auth.authFetch('/api/drafts');
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const drafts = await res.json();
    if (!drafts.length) { showDraftError('No draft configured.'); return; }

    // The newest league's draft comes first: the site follows the current season.
    // Teams are built at Start, so a viewer needn't own a team to open it, the
    // server tells us our team id once it exists.
    seasonDrafts = drafts;
    draftId = drafts[0].id;
    leagueId = drafts[0].leagueId ?? null;
  } catch (e) {
    showDraftError(`Can't load the draft, ${e.message}`);
  }
}

// Fill the draft tab (state + roster) and open the realtime connection. Runs AFTER
// we've landed on the remembered tab, so it never delays that; a no-op when there's
// no draft configured.
async function hydrateDraft() {
  if (draftId == null) return;
  try {
    // Warm the schedule so the Teambuilder tab can seed a blank team per matchup on
    // the very first open (best-effort, non-blocking).
    if (leagueId != null) warmMatchups().catch(() => {});
    if (leagueId != null && Auth.user()) warmRosterKey();

    await refreshDraft();
    // Now that draft state (incl. the ready set) is loaded, re-render the roster
    // so ready markers show on first paint.
    loadPlayers();
    await connect();
  } catch (e) {
    showDraftError(`Can't load the draft, ${e.message}`);
  }
}

function teardownDraft() {
  if (conn) { try { conn.stop(); } catch { /* already down */ } conn = null; }
  clearInterval(pollTimer);
  pollTimer = null;
  draftId = null;
  leagueId = null;
  draft = null;
  myTeamId = null;
  clockTimers = [];
  seasonDrafts = [];
  viewSeason = CURRENT_SEASON;
  viewSeasonName = null;
  seasonRequest++;
  scheduleData = null;
  currentSchedule = null;
  playoffsData = null;
  renderedPicks = 0; // force a clean rebuild of the feed for the next draft
}

// Coalesce concurrent refreshes: making a pick awaits its own refresh, and the
// SignalR 'pickMade' broadcast fires one too, without this they'd both GET and
// both re-render for the same change.
let refreshInFlight = null;
function refreshDraft() {
  if (draftId == null || viewingPastSeason()) return Promise.resolve();
  if (refreshInFlight) return refreshInFlight;
  refreshInFlight = (async () => {
    try {
      const res = await Auth.authFetch(`/api/drafts/${draftId}`);
      if (res.status === 401) return signedOut();
      if (viewingPastSeason()) return; // a past season took the tab while this was in flight
      if (!res.ok) { showDraftError(`Can't reach the draft (${res.status})`); return; }
      render(await res.json());
      showDraftError('');
    } finally {
      refreshInFlight = null;
    }
  })();
  return refreshInFlight;
}

// The URL's season: the Draft, Teams, Schedule, Playoffs, Standings, Reroll, Tier
// list, Tier Shifts and Tiering tabs follow it, and Stats and Draft Stats start on
// it. Their caches drop and whichever of them is open reloads.
function showSeason(season, name = seasonNameOf(season, statsSeasons)) {
  viewSeason = season;
  viewSeasonName = name;
  statsFilter.season = season;
  draftStatsSeason = season;
  scheduleData = null;
  playoffsData = null;
  scoreboardData = null;
  let teams = null;
  if (!el.teamPage.hidden) teams = openTeamsTab();
  else if (currentView === 'schedule') ensureSchedule();
  else if (currentView === 'playoffs') ensurePlayoffs();
  else if (currentView === 'scoreboard') ensureScoreboard();
  else if (currentView === 'reroll') ensureReroll();
  else if (currentView === 'tiershifts') ensureTierShifts();
  else if (currentView === 'tierlist') ensureTierList();
  else if (currentView === 'stats') ensureStats();
  else if (currentView === 'draftstats') ensureDraftStats();
  resetTiers();
  if (currentView === 'tiers') ensureTiers();
  return Promise.all([teams, showDraftSeason(season)]);
}

// Live updates only ever refresh the current season (refreshDraft).
async function showDraftSeason(season) {
  const request = ++seasonRequest;
  renderedPicks = 0;
  showDraftError('');
  if (!viewingPastSeason()) {
    await refreshDraft();
    loadPlayers();
    return;
  }
  try {
    const target = draftForSeason(seasonDrafts, season);
    if (!target) throw new Error('none for this season');
    const res = await Auth.authFetch(`/api/drafts/${target.id}`);
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const s = await res.json();
    if (request !== seasonRequest) return; // a newer selection owns the tab
    render(s);
    renderSeasonCoaches(s);
  } catch (e) {
    if (request === seasonRequest) showDraftError(`Can't load the draft, ${e.message}`);
  }
}

function render(s) {
  draft = s;
  // Which team is mine is decided by the server (teams are created at Start),
  // never config or the cached session.
  myTeamId = s.myTeamId ?? null;
  paintRosterMarks();

  renderOnClock(s, s.onClock ?? []);
  renderTurnCountdown(s);
  renderUpNext(el.upNext, s, myTeamId, viewSeason);
  // Once the draft is done there's no one on the clock, hide that box for
  // non-admins (admins keep it for oversight).
  // A past season's draft is read-only: admin controls are for the current one.
  const isAdmin = !!s.isAdmin && s.current;
  el.onClockBox.hidden = s.state === 'Complete' && !isAdmin;
  el.pickNo.textContent = s.state === 'Complete' ? 'done' : `${s.pickNumber} / ${s.totalPicks}`;

  // Pre-start settings (admin only). Populate from state but never clobber an
  // input the admin is actively editing.
  const showSettings = s.state === 'NotStarted' && isAdmin;
  el.draftSettings.hidden = !showSettings;
  if (showSettings) {
    if (document.activeElement !== el.setWeeks) el.setWeeks.value = s.weeks;
    if (document.activeElement !== el.setTimeout) el.setTimeout.value = s.pickTimerSeconds / 3600;
    // The season is capped at one full round-robin, so with few players it runs
    // shorter than the setting. Show what will actually be scheduled.
    if (el.weeksHint) {
      const players = (s.teams?.length) || (s.ready?.length) || 0;
      const eff = s.scheduledWeeks;
      el.weeksHint.textContent = (eff != null && players >= 2 && eff < s.weeks)
        ? `With ${players} players the season runs ${eff} week${eff === 1 ? '' : 's'} (one full round-robin).`
        : '';
    }
  }

  // Ready-up toggle (header): only a coach, only before the draft starts.
  if (s.canReady) {
    el.ready.hidden = false;
    el.ready.textContent = s.myReady ? 'Leave draft' : '✓ Ready up';
    el.ready.classList.toggle('ready-in', !!s.myReady);
  } else {
    el.ready.hidden = true;
  }

  // Banner for any non-running state.
  if (s.state !== 'Running') {
    el.banner.hidden = false;
    el.banner.textContent = s.state === 'Complete'
      ? 'Draft complete, every pick is in.'
      : s.state === 'NotStarted' ? 'Waiting for an admin to start the draft.'
      : `Draft is ${s.state.toLowerCase()}.`;
  } else {
    el.banner.hidden = true;
  }

  // Play and Undo are admin-only. isAdmin comes from the draft state (live DB),
  // not the cached login token, a demoted coach must not keep seeing admin controls.
  const canUndo = isAdmin && s.picks.length > 0 && s.state !== 'NotStarted';
  el.play.hidden = !(isAdmin && (s.state === 'NotStarted' || s.state === 'Paused'));
  el.rollback.hidden = !canUndo;
  // Abort is admin-only and only meaningful once the draft has begun.
  el.abort.hidden = !(isAdmin && s.state !== 'NotStarted');
  // Pokédex refresh: admin-only, in every draft state. It re-pulls the pool and
  // nothing else, sparing drafted and currently-offered mons, so it's safe to run
  // mid-draft and after it (see PokedexSync.RefreshAsync).
  if (el.syncPokedex) el.syncPokedex.hidden = !isAdmin;
  // Invite links are the only route from visitor to player, so the button is up
  // in every draft state, not just the lobby.
  if (el.copyInvite) el.copyInvite.hidden = !isAdmin;
  if (el.copyInviteMsg && el.copyInvite?.hidden) el.copyInviteMsg.hidden = true;
  if (el.syncPokedexMsg && el.syncPokedex?.hidden) el.syncPokedexMsg.hidden = true;
  // Season simulator: admin-only, pre-start (same context as Start). Shown on
  // the live site too, the server runs in Development so the endpoint exists,
  // and it's admin-gated server-side.
  el.simSeason.hidden = !(isAdmin && s.state === 'NotStarted');
  el.simRandomSeason.hidden = !(isAdmin && s.state === 'NotStarted');
  el.simRandom16.hidden = !(isAdmin && s.state === 'NotStarted');
  // Snapshot is useful once there's a season to capture (drafting or done).
  el.snapshotSeason.hidden = !(isAdmin && s.state !== 'NotStarted');
  el.newSeason.hidden = !s.isAdmin;
  el.deleteSeason.hidden = !s.isAdmin;
  el.restoreSeason.hidden = !isAdmin; // restore into any state (it wipes first)
  el.simBattlesLabel.hidden = !(isAdmin && s.state === 'NotStarted'); // the random-sim battles toggle
  el.demoTeamsLabel.hidden = !(isAdmin && s.state === 'NotStarted'); // build demo teams for every player
  // Admin-only. Shown in any state so it's always reachable; the server only
  // readies the new dummy into a not-yet-started draft (otherwise it's just an
  // account). Most useful pre-start, to fill the roster before the draft.
  if (el.addDummy) el.addDummy.hidden = !isAdmin;
  // Bulk-ready every dummy: only useful before the draft starts (readying is a
  // pre-start action), so hide it once running/complete.
  if (el.readyAllDummies) el.readyAllDummies.hidden = !(isAdmin && s.state === 'NotStarted');

  renderTurn(s);
  renderTeamRows(s);
  renderPicks(s);
}

// The signed-in coach's own turns lead the cards; the box and timers keep server order.
const ownSlotFirst = (slots) => [
  ...slots.filter((slot) => slot.teamId === myTeamId),
  ...slots.filter((slot) => slot.teamId !== myTeamId),
];

// One line per coach on the clock in both the "On the clock" and "Time left"
// columns, so each name sits beside its own timer.
function renderOnClock(s, slots) {
  const line = (slot) => {
    const row = document.createElement('div');
    row.textContent = teamName(slot.teamId);
    row.classList.toggle('mine', myTeamId != null && slot.teamId === myTeamId);
    return linkCoach(row, coachIdOf(slot.teamId), viewSeason);
  };
  if (!slots.length) el.onClock.textContent = '–';
  else el.onClock.replaceChildren(...slots.map(line));

  clockTimers = !s.current ? [] : slots.map((slot) => ({
    node: document.createElement('div'),
    deadline: slot.secondsRemaining == null ? null : Date.now() + slot.secondsRemaining * 1000,
  }));
  if (clockTimers.length) el.timer.replaceChildren(...clockTimers.map((t) => t.node));
  else el.timer.textContent = '–';
  renderTimer();
}

function renderTimer() {
  const pad = (n) => String(n).padStart(2, '0');
  for (const { node, deadline } of clockTimers) {
    if (deadline == null) { node.textContent = '–'; node.classList.remove('low'); continue; }
    const left = Math.max(0, Math.round((deadline - Date.now()) / 1000));
    const h = Math.floor(left / 3600);
    const m = Math.floor((left % 3600) / 60);
    const sec = left % 60;
    // Show hours only when the timeout is long (a 24h default reads as "23:59:12").
    node.textContent = h > 0 ? `${h}:${pad(m)}:${pad(sec)}` : `${m}:${pad(sec)}`;
    node.classList.toggle('low', left <= 30);
  }
}

// "N picks until you're up" for the logged-in coach: a quick read of how close
// their turn is without counting the board by hand. picksUntilMyTurn is computed
// server-side (see the draft-state endpoint); null when the caller has no team,
// the draft isn't running, or their roster is already full.
function renderTurnCountdown(s) {
  const box = el.turnCountdown;
  if (!box) return;
  const n = s.picksUntilMyTurn;
  if (n == null) { box.hidden = true; box.textContent = ''; return; }
  box.hidden = false;
  box.classList.toggle('is-mine', n === 0); // you're on the clock right now
  box.classList.toggle('is-soon', n > 0 && n <= 2); // next up-ish
  box.textContent = n === 0
    ? "You're on the clock!"
    : `${n} pick${n === 1 ? '' : 's'} until you're up`;
}

// The tier buttons + offered options. Shown to everyone while the draft runs, so
// the league can watch the options come up, but only the coach on the clock can
// act; everybody else (including the admin) gets the same panel read-only.
function renderTurn(s) {
  if (s.state !== 'Running' || !s.current) { el.turn.hidden = true; el.turnCards.replaceChildren(); return; }
  el.turn.hidden = false;
  el.turnCards.replaceChildren(...ownSlotFirst(s.onClock ?? []).map((slot) => turnCard(slot, s)));
}

// Each team on the clock gets its picks so far at the foot of its turn card, every
// sprite glowing in its tier colour. A team holding both parallel turns shows once,
// on its first card. Rows are kept per team and rebuilt only when that team's picks
// change, so each refresh keeps the loaded sprites.
const teamRows = new Map();
function renderTeamRows(s) {
  const running = s.state === 'Running' && s.current;
  const drafting = new Set();
  for (const card of running ? el.turnCards.children : []) {
    const teamId = Number(card.dataset.teamId);
    if (drafting.has(teamId)) continue;
    drafting.add(teamId);
    const picks = s.picks.filter((p) => p.teamId === teamId);
    if (!picks.length) continue;
    const row = teamRows.get(teamId) ?? { node: Object.assign(document.createElement('div'), { className: 'team-row' }), key: '' };
    teamRows.set(teamId, row);
    card.append(row.node);
    const key = picks.map((p) => `${p.pickNumber}:${p.tier}:${p.sprite}`).join(',');
    if (key === row.key) continue;
    row.key = key;
    row.node.replaceChildren(...picks.map((p) => {
      const tile = document.createElement('span');
      tile.className = `team-mon tier--${p.tier}`;
      tile.title = p.name;
      tile.append(monImg(p));
      return tile;
    }));
  }
  for (const [teamId, row] of teamRows) {
    if (drafting.has(teamId)) continue;
    row.node.remove();
    teamRows.delete(teamId);
  }
}

// One card per team on the clock, the signed-in coach's own first. Only that card
// is interactive; the server enforces it too, disabling avoids a doomed click.
function turnCard(slot, s) {
  const canAct = myTeamId != null && slot.teamId === myTeamId && slot.secondsRemaining != null;
  const openTier = slot.offered.length ? slot.offered[0].tier : null;
  const onClockName = teamName(slot.teamId);

  const card = document.createElement('div');
  card.className = `card turn${canAct ? '' : ' readonly'}`;
  card.dataset.teamId = slot.teamId;

  const label = document.createElement('div');
  label.className = 'label';
  if (canAct) {
    label.textContent = openTier ? `Your pick, ${openTier} tier` : 'Your pick, choose a tier';
  } else {
    const coach = linkCoach(
      Object.assign(document.createElement('span'), { textContent: onClockName }),
      coachIdOf(slot.teamId),
      viewSeason);
    label.replaceChildren(coach, openTier ? ` is picking, ${openTier} tier` : ' is on the clock');
  }

  // Remaining slots per tier = allowed − already picked by this card's team.
  const rule = (t) => s.tierRules.find((r) => r.tier === t) ?? { slotsPerTeam: 0 };
  const used = (t) => s.picks.filter((p) => p.teamId === slot.teamId && (p.slot ?? p.tier) === t).length;

  const tiers = document.createElement('div');
  tiers.className = 'tiers';
  tiers.replaceChildren(...TIERS.map((key, ordinal) => {
    const remaining = rule(key).slotsPerTeam - used(key);
    const b = document.createElement('button');
    b.className = `tier tier--${key}`;
    b.innerHTML = `<span class="tier-key">${key}</span><span class="tier-left">${remaining} left</span>`;
    b.disabled = !canAct || remaining <= 0 || (openTier !== null && openTier !== key);
    b.classList.toggle('open', openTier === key);
    if (canAct) b.onclick = () => offer(ordinal);
    return b;
  }));

  const options = document.createElement('div');
  options.className = 'options';
  if (!slot.offered.length) {
    options.replaceChildren(Object.assign(document.createElement('p'), {
      className: 'muted',
      textContent: canAct ? 'Pick a tier to see your options.' : 'Waiting for a tier to be opened.',
    }));
  } else {
    options.replaceChildren(...slot.offered.map((o) => {
      const mon = document.createElement('button');
      mon.className = 'mon';
      mon.disabled = !canAct;
      mon.append(monImg(o));
      const name = document.createElement('span');
      name.className = 'mon-name';
      name.textContent = o.name;
      const t = document.createElement('span');
      t.className = 'mon-tier';
      t.textContent = o.tier;
      mon.append(name, t);
      // C-tier options carry a rolled Tera type, shown underneath the option.
      if (o.teraType) mon.append(teraTag(o.teraType));
      if (canAct) mon.onclick = () => pick(o.pokemonEntryId);
      return mon;
    }));
  }

  card.append(label, tiers, options);

  // Skip is the on-clock coach's own choice, and only once they've opened a tier
  // and are looking at options, not during tier selection. The pick still comes
  // back to them in a later cycle; they don't lose the slot.
  const mySkips = s.teams.find((t) => t.id === slot.teamId)?.skipsRemaining ?? 0;
  if (canAct && mySkips > 0 && openTier !== null) {
    const foot = document.createElement('div');
    foot.className = 'turn-foot';
    const skipBtn = document.createElement('button');
    skipBtn.className = 'skip-btn';
    skipBtn.textContent = `Skip pick (${mySkips} left)`;
    skipBtn.onclick = skip;
    foot.append(skipBtn);
    card.append(foot);
  }
  return card;
}

// The "passed" run: dimmed sprites of the options offered but not taken, with a
// "passed" label. Shared by pick rows (manual/auto) and skip rows so they render
// identically. `json` is the stored [{name,sprite,dexNumber,tier}] JSON, or null.
// Returns a .pick-others div (empty when there's nothing passed).
function passedRun(json) {
  const passed = document.createElement('div');
  passed.className = 'pick-others';
  let others = [];
  try { others = json ? JSON.parse(json) : []; } catch { /* ignore bad json */ }
  if (others.length) {
    for (const o of others) {
      const img = document.createElement('img');
      img.className = 'pick-other-img';
      img.alt = o.name;
      img.title = o.name;
      img.loading = 'lazy';
      applySprite(img, o);
      passed.append(img);
      // Rejected C-tier options carry the Tera type they were offered with: show
      // its type symbol beside the sprite.
      if (o.teraType) passed.append(teraIcon(o.teraType));
    }
  }
  return passed;
}

// The running feed, newest first.
// Build one row of the pick feed. Rows never change once made (a pick is
// immutable; a rollback removes the last one), so the feed can be rendered
// incrementally, see renderPicks.
function pickRow(p) {
  const li = document.createElement('li');
  // The shared tier-fill standard: tier lip + wash, and a --mine highlight for
  // a pick made by the signed-in user's own team.
  const mine = myTeamId != null && p.teamId === myTeamId;
  li.className = `pick tier-fill tier--${p.tier}${mine ? ' tier-fill--mine' : ''}`;

  // Column 1, the draft pick itself: number, sprite, name, and (C-tier) its Tera
  // chip right after the name so it reads as part of the pick, not the passed run.
  const main = document.createElement('div');
  main.className = 'pick-main';
  const num = document.createElement('span');
  num.className = 'pick-num';
  num.textContent = `#${p.pickNumber}`;
  const name = document.createElement('span');
  name.className = 'pick-name';
  name.textContent = p.name;
  main.append(num, monImg(p), name);
  if (p.teraType) {
    const tera = document.createElement('span');
    tera.className = 'pick-tera';
    tera.append(teraIcon(p.teraType));
    main.append(tera);
  }

  // Column 2, the options offered but passed on this turn (dimmed sprites). Left.
  const passed = passedRun(p.otherOptions);

  // Column 3, who drafted it and the tier (+ auto badge). Right.
  const end = document.createElement('div');
  end.className = 'pick-end';
  const who = document.createElement('span');
  who.className = 'pick-team';
  who.textContent = teamName(p.teamId);
  linkCoach(who, coachIdOf(p.teamId), viewSeason);
  const badge = document.createElement('span');
  badge.className = `tier-badge tier-badge--${p.tier}`;
  badge.textContent = p.tier;
  end.append(who, badge);
  if (p.wasAutoPick) {
    const auto = document.createElement('span');
    auto.className = 'auto';
    auto.textContent = 'auto';
    end.append(auto);
  }
  if (p.wasReroll) {
    const reroll = document.createElement('span');
    reroll.className = 'auto';
    reroll.textContent = 'reroll';
    end.append(reroll);
  }
  if (p.replaced) li.classList.add('pick--replaced');

  li.append(main, passed, end);
  return li;
}

// A passed turn in the feed: a coach's voluntary skip, or the engine's forced
// pass when nothing was eligible ('auto'). Mirrors pickRow's 3-column grid (with
// an empty middle) so it lines up down the feed.
function skipRow(sk) {
  const li = document.createElement('li');
  // The signed-in coach's own skips get the same "mine" accent as their picks.
  const mine = myTeamId != null && sk.teamId === myTeamId;
  li.className = `pick pick--skip${mine ? ' tier-fill--mine' : ''}`;

  const main = document.createElement('div');
  main.className = 'pick-main';
  const num = document.createElement('span');
  num.className = 'pick-num';
  num.textContent = '–';
  const label = document.createElement('span');
  label.className = 'pick-name pick-skip-label';
  label.textContent = 'Skipped';
  main.append(num, label);

  // The options they passed on by skipping (same "passed" run as a pick row).
  const mid = passedRun(sk.otherOptions);

  const end = document.createElement('div');
  end.className = 'pick-end';
  const who = document.createElement('span');
  who.className = 'pick-team';
  who.textContent = teamName(sk.teamId);
  linkCoach(who, coachIdOf(sk.teamId), viewSeason);
  const badge = document.createElement('span');
  badge.className = 'pick-skip-badge';
  badge.textContent = sk.wasAuto ? 'auto' : 'skip';
  end.append(who, badge);

  li.append(main, mid, end);
  return li;
}

// The running feed, newest first. Rendered incrementally: a new pick just
// prepends its row. The old code rebuilt the whole list every refresh, which
// re-created and re-fetched every sprite in it, so each pick got slower as the
// feed grew. A full rebuild only happens when the list shrinks (rollback/abort).
// Picks and skips as one chronological feed. A skip recorded after N picks slots
// in right after pick #N (before #N+1); ties break by id. Both kinds only ever
// append at the tail in real time, so the incremental render below still holds.
function buildFeed(s) {
  const items = (s.picks || []).map(p => ({ kind: 'pick', a: p.pickNumber, b: 0, c: 0, data: p }));
  for (const sk of s.skips || []) items.push({ kind: 'skip', a: sk.afterPickNumber, b: 1, c: sk.id, data: sk });
  items.sort((x, y) => x.a - y.a || x.b - y.b || x.c - y.c);
  return items;
}

function feedRow(item) {
  return item.kind === 'skip' ? skipRow(item.data) : pickRow(item.data);
}

let renderedPicks = 0;
function renderPicks(s) {
  const feed = buildFeed(s);
  if (!feed.length) {
    if (renderedPicks !== 0 || !el.picks.firstElementChild) {
      el.picks.innerHTML = '<li class="muted">No picks yet.</li>';
      renderedPicks = 0;
      sizePicks();
    }
    return;
  }
  if (feed.length < renderedPicks || renderedPicks === 0) {
    // Fresh feed, or the list shrank, rebuild from scratch.
    el.picks.replaceChildren(...[...feed].reverse().map(feedRow));
    renderedPicks = feed.length;
    sizePicks();
  } else if (feed.length > renderedPicks) {
    // Only the new rows need building; prepend so the newest lands on top and the
    // existing rows (and their already-loaded sprites) are left untouched.
    for (let i = renderedPicks; i < feed.length; i++) el.picks.prepend(feedRow(feed[i]));
    renderedPicks = feed.length;
    sizePicks();
  }
}

// Grow the picks feed down to the bottom of the window, then let it scroll.
// Recomputed on every render, on tab switches, and on resize, because what sits
// above it, the turn panel especially, changes height.
function sizePicks() {
  const view = document.getElementById('view-draft');
  if (!el.picks || !view || view.hidden) return;
  // On the stacked narrow layout the roster sits above the draft, so the pick
  // card starts low (often below the fold). Pinning its bottom to the viewport
  // would leave ~0 height and no way to reach it, so drop the cap and let the
  // list flow at full height and the whole page scroll to it instead.
  if (window.matchMedia('(max-width: 620px)').matches) {
    el.picks.style.maxHeight = '';
    return;
  }
  const card = el.picks.closest('.card');
  if (!card) return;
  // Anchor the *card's* bottom to the viewport, not the list's top. The card wraps
  // the list in a label + padding + border, and main adds its own bottom padding;
  // sizing off the list's top alone ignores all of that and lets the list grow ~a
  // card-padding taller than the space, spilling past the window and adding a page
  // scrollbar. `chrome` is everything in the card that isn't the list, measured live
  // so it stays correct if the styling changes.
  const cardRect = card.getBoundingClientRect();
  const chrome = cardRect.height - el.picks.getBoundingClientRect().height;
  const pageGap = 20; // main's bottom padding / a little breathing room
  const avail = window.innerHeight - cardRect.top - chrome - pageGap;
  el.picks.style.maxHeight = `${Math.max(0, avail)}px`;
}


// ── draft actions ──────────────────────────────────────────────────────

async function postDraft(path, body) {
  const res = await Auth.authFetch(path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
  });
  if (res.ok) return null;
  if (res.status === 403) return "That isn't your team";
  try { return (await res.json()).error ?? `Failed (${res.status})`; }
  catch { return `Failed (${res.status})`; }
}

async function offer(tierOrdinal) {
  showDraftError(await postDraft(`/api/drafts/${draftId}/offer`, { teamId: myTeamId, tier: tierOrdinal }) ?? '');
  await refreshDraft();
}

async function pick(pokemonEntryId) {
  showDraftError(await postDraft(`/api/drafts/${draftId}/pick`, { teamId: myTeamId, pokemonEntryId }) ?? '');
  await refreshDraft();
}

async function skip() {
  showDraftError(await postDraft(`/api/drafts/${draftId}/skip`, { teamId: myTeamId }) ?? '');
  await refreshDraft();
}

// ── live connection ────────────────────────────────────────────────────

function setConn(up) {
  // Poll only while the socket is down, so a hub outage degrades to a slower
  // page instead of a dead one.
  clearInterval(pollTimer);
  pollTimer = up ? null : setInterval(refreshDraft, 5000);
}

async function connect() {
  if (typeof signalR === 'undefined') { setConn(false); return; }
  const { apiBase } = window.DRAFT_CONFIG;
  conn = new signalR.HubConnectionBuilder()
    // A browser can't set headers on the WebSocket handshake, so SignalR sends
    // the token as a query param. Re-read per attempt for post-refresh reconnects.
    .withUrl(`${apiBase}/hubs/draft`, { accessTokenFactory: () => Auth.accessToken() })
    .withAutomaticReconnect()
    .build();

  ['turnChanged', 'pickMade', 'optionsOffered', 'pickSkipped', 'pickRolledBack', 'draftStateChanged']
    .forEach((evt) => conn.on(evt, () => refreshDraft()));

  // Picks / skips change the draft analytics, drop the cache and, if that tab is
  // open, refresh it live.
  ['pickMade', 'pickSkipped', 'pickRolledBack', 'draftStateChanged'].forEach((evt) =>
    conn.on(evt, () => { resetDraftStats(); if (!$('view-draftstats')?.hidden) ensureDraftStats(); }));

  // Any reroll change rebuilds the feed and drops the drafted-mon caches.
  conn.on('rerollChanged', () => {
    if (!$('view-reroll')?.hidden) ensureReroll();
    renderedPicks = 0;
    poolCache = null;
    resetDraftStats();
    refreshDraft();
  });

  // An admin edited a tier: the pool changed, so the tier list refetches.
  conn.on('poolChanged', poolChanged);

  // Roster changes (someone signed in / was removed) fan out to all clients.
  conn.on('playersChanged', () => { loadPlayers(); renderImpersonation(Auth.user()); });

  // Someone readied up or left before the draft, update the button + markers.
  conn.on('readyChanged', async () => { await refreshDraft(); loadPlayers(); });

  // A match was scored or the schedule was regenerated, refresh the tab if it's
  // been opened (scheduleData is set on first view) so results land live.
  conn.on('scheduleChanged', () => {
    // Your next unplayed game may have changed (a result landed, or the schedule was
    // regenerated). When the schedule is open, ensureSchedule reloads it and repaints
    // the roster marks at its end; otherwise repaint them on their own.
    // Only the current season changes, so a past season on view keeps its caches.
    currentSchedule = null;
    const current = !viewingPastSeason();
    if (current && scheduleData) ensureSchedule();
    else refreshNextMatchup();
    // A scored match changes standings + stat leaders. Drop the cache; refresh
    // now only if the scoreboard is the view being looked at.
    if (current) scoreboardData = null;
    resetStats();
    if (current && !$('view-scoreboard')?.hidden) ensureScoreboard();
    powerData = null;
    if (!$('view-power')?.hidden) ensurePower();
    if (current && !$('view-playoffs')?.hidden) ensurePlayoffs();
  });

  conn.onreconnected(async () => { setConn(true); await conn.invoke('JoinDraft', draftId); await loadPlayers(); await refreshDraft(); });
  conn.onclose(() => setConn(false));

  try {
    await conn.start();
    await conn.invoke('JoinDraft', draftId);
    setConn(true);
  } catch {
    setConn(false);
  }
}

// ── tabs ───────────────────────────────────────────────────────────────
// Draft is the default view; Teambuilder embeds the Showdown builder. The
// iframe is loaded on first open, not at sign-in, so the draft view stays snappy.

// ── tier list ────────────────────────────────────────────────────────────
// A browse view of the whole pool, grouped by tier, with type + role filters.
// Roles are derived from base stats (we have no move data), so they're rough
// signposts, not a full competitive classification.

// ALL_TYPES, ROLES and rolesOf live in pool-logic.js (loaded first) as globals,
// so the filter logic can be unit-tested and benchmarked headlessly.

const poolBySeason = new Map(); // season selection → its pool; past seasons are frozen
let poolCache = null;            // the pool the tier list shows
let tierListRequest = 0;
let tlBuilt = false;

function resetTierList() {
  poolBySeason.clear();
  poolCache = null;
  tierListRequest++;
}

// A tier edit in any season: every cached pool may be stale.
function poolChanged() {
  poolBySeason.clear();
  poolCache = null;
  if (!$('view-tierlist')?.hidden) ensureTierList();
}

async function ensureTierList() {
  if (!tlBuilt) buildTierFilters();
  const season = viewSeason;
  const request = ++tierListRequest;
  poolCache = poolBySeason.get(season) ?? null;
  if (poolCache == null) {
    el.tlCount.textContent = '';
    el.tlBody.replaceChildren(muted('Loading…'));
    try {
      const res = await Auth.authFetch(poolPath(season));
      if (!res.ok) throw new Error(`Failed (${res.status})`);
      const pool = await res.json();
      poolBySeason.set(season, pool);
      if (request !== tierListRequest) return; // a newer selection owns the tab
      poolCache = pool;
    } catch (e) {
      if (request === tierListRequest) el.tlBody.replaceChildren(muted(`Couldn't load the pool, ${e.message}`));
      return;
    }
  }
  renderTierList();
}

let tierShiftsRequest = 0;

const SHIFT_GROUPS = [
  { change: 'up', title: 'Rises' },
  { change: 'down', title: 'Drops' },
  { change: 'added', title: 'Added' },
  { change: 'removed', title: 'Removed' },
];
const SHIFT_ARROWS = { up: '▲', down: '▼' };
const SHIFT_MARKS = { ...SHIFT_ARROWS, added: '+' };

// A tier list card's mark for its Tier Shifts entry (the pool row's shift).
function tlShiftMark(shift) {
  const mark = document.createElement('span');
  mark.className = `tl-mon-shift tl-mon-shift--${shift.change}`;
  mark.textContent = SHIFT_MARKS[shift.change];
  mark.title = shift.from ? `${shift.from} → ${shift.to}` : 'New';
  mark.setAttribute('role', 'img');
  mark.setAttribute('aria-label', mark.title);
  return mark;
}

function resetTierShifts() {
  tierShiftsRequest++;
}

async function ensureTierShifts() {
  const request = ++tierShiftsRequest;
  const body = $('tiershifts-body');
  body.replaceChildren(muted('Loading…'));
  try {
    const res = await Auth.authFetch(tierShiftsPath(viewSeason));
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const data = await res.json();
    if (request === tierShiftsRequest) renderTierShifts(data);
  } catch (e) {
    if (request === tierShiftsRequest) body.replaceChildren(muted(`Couldn't load the tier shifts, ${e.message}`));
  }
}

function shiftTierBadge(tier) {
  const badge = document.createElement('span');
  badge.className = `tier-badge tier-badge--${tier}`;
  badge.textContent = tier;
  return badge;
}

function shiftRow(shift) {
  const li = document.createElement('li');
  li.className = `dstat-row tier-entry tier--${shift.to ?? shift.from} shift-row shift-row--${shift.change}`;
  const name = document.createElement('span');
  name.className = 'dstat-name';
  name.textContent = shift.name;
  const tiers = document.createElement('span');
  tiers.className = 'shift-tiers';
  if (shift.from && shift.to) {
    const arrow = document.createElement('span');
    arrow.className = 'shift-arrow';
    arrow.textContent = SHIFT_ARROWS[shift.change];
    tiers.append(shiftTierBadge(shift.from), arrow, shiftTierBadge(shift.to));
  } else {
    tiers.append(shiftTierBadge(shift.to ?? shift.from));
  }
  li.append(monImg(shift), name, tiers);
  return li;
}

function renderTierShifts(data) {
  const body = $('tiershifts-body');
  if (data.previous == null) { body.replaceChildren(muted('No earlier season.')); return; }
  if (!data.shifts.length) { body.replaceChildren(muted('No tier changes.')); return; }
  const grid = document.createElement('div');
  grid.className = 'dstat-grid';
  for (const { change, title } of SHIFT_GROUPS) {
    const rows = data.shifts.filter((s) => s.change === change);
    if (!rows.length) continue;
    const card = dstatCard(title);
    const ol = document.createElement('ol');
    ol.className = 'dstat-list';
    ol.append(...rows.map(shiftRow));
    card.append(ol);
    grid.append(card);
  }
  body.replaceChildren(grid);
}

function tlCheckbox(value, cls) {
  const label = document.createElement('label');
  label.className = 'tl-check';
  const cb = document.createElement('input');
  cb.type = 'checkbox';
  cb.value = value;
  if (cls) cb.className = cls;
  cb.onchange = renderTierList;
  label.append(cb, document.createTextNode(' ' + value));
  return label;
}

function buildTierFilters() {
  tlBuilt = true;
  el.tlTiers.replaceChildren(...TIERS.map((t) => tlCheckbox(t, `tl-tier-cb tl-tier-cb--${t}`)));
  for (const sel of [el.tlType1, el.tlType2]) sel.onchange = renderTierList; // options filled per render
  el.tlRoles.replaceChildren(...ROLES.map(([name]) => tlCheckbox(name)));
  el.tlSearch.oninput = renderTierList;
  el.tlAvailable.onchange = renderTierList;
  el.tlClear.onclick = () => {
    el.tlSearch.value = '';
    el.tlType1.value = '';
    el.tlType2.value = '';
    el.tlAvailable.checked = false;
    [...el.tlTiers.querySelectorAll('input'), ...el.tlRoles.querySelectorAll('input')]
      .forEach((c) => { c.checked = false; });
    renderTierList();
  };

  // Mobile: the filter column is an accordion that expands out of the button.
  // The Filters button toggles it; Done collapses it. Both are display:none on
  // desktop, so these handlers are inert there.
  if (el.tlFilterOpen) el.tlFilterOpen.onclick = () => {
    const open = el.tlFilters.classList.toggle('open');
    el.tlFilterOpen.classList.toggle('open', open);
    // The button is sticky, so it can be tapped from anywhere down the list; the
    // panel folds out at the top, so bring that into view when opening.
    if (open) window.scrollTo({ top: 0, behavior: 'smooth' });
  };
  if (el.tlDone) el.tlDone.onclick = closeTierFilters;
}

// Collapse the mobile filter panel. No-op when already closed / on desktop, so
// it's safe to call on any view switch.
function closeTierFilters() {
  if (el.tlFilters) el.tlFilters.classList.remove('open');
  if (el.tlFilterOpen) el.tlFilterOpen.classList.remove('open');
}

const tlChecked = (container) => [...container.querySelectorAll('input:checked')].map((c) => c.value);

// Snapshot the current filter controls into a plain criteria object, so the
// actual filtering is done by the pure poolMatches (in pool-logic.js).
function tlCriteria() {
  return {
    search: el.tlSearch.value,
    availableOnly: el.tlAvailable.checked,
    tiers: tlChecked(el.tlTiers),
    type1: el.tlType1.value,
    type2: el.tlType2.value,
    roles: tlChecked(el.tlRoles),
  };
}

// Passes every active filter except the one named, the basis for facet counts.
const tlPasses = (m, skip) => poolMatches(m, tlCriteria(), skip);

function tlTypesPresent(skip) {
  const s = new Set();
  for (const m of poolCache) if (tlPasses(m, skip)) { if (m.type1) s.add(m.type1); if (m.type2) s.add(m.type2); }
  return s;
}

function tlFillSelect(sel, avail) {
  const cur = sel.value;
  sel.replaceChildren(new Option('Any type', ''), ...ALL_TYPES.filter((t) => avail.has(t)).map((t) => new Option(t, t)));
  sel.value = (cur === '' || avail.has(cur)) ? cur : '';
}

// Resize every facet's options to only what's still reachable given the others.
function tlRefreshFacets() {
  tlFillSelect(el.tlType1, tlTypesPresent('type1'));
  const t2 = tlTypesPresent('type2');
  if (el.tlType1.value) t2.delete(el.tlType1.value); // no picking the same type twice
  tlFillSelect(el.tlType2, t2);

  const tierBase = poolCache.filter((m) => tlPasses(m, 'tier'));
  for (const label of el.tlTiers.children) {
    const cb = label.querySelector('input');
    const ok = cb.checked || tierBase.some((m) => m.tier === cb.value);
    cb.disabled = !ok;
    label.classList.toggle('off', !ok);
  }
  const full = poolCache.filter((m) => tlPasses(m, null));
  for (const label of el.tlRoles.children) {
    const cb = label.querySelector('input');
    const ok = cb.checked || full.some((m) => rolesOf(m).includes(cb.value));
    cb.disabled = !ok;
    label.classList.toggle('off', !ok);
  }
}

function renderTierList() {
  if (poolCache == null) return;
  if (!poolCache.length) {
    el.tlCount.textContent = '';
    el.tlBody.replaceChildren(muted('This season has no tier list.'));
    return;
  }
  tlRefreshFacets(); // narrow the dropdowns/checkboxes before filtering
  const filtered = poolCache.filter((m) => tlPasses(m, null));
  el.tlCount.textContent = `${filtered.length} of ${poolCache.length} shown`;

  const byTier = { S: [], A: [], B: [], C: [] };
  for (const m of filtered) (byTier[m.tier] ??= []).push(m);

  const frag = document.createDocumentFragment();
  for (const tier of TIERS) {
    const mons = byTier[tier];
    if (!mons || !mons.length) continue;
    const sec = document.createElement('section');
    sec.className = 'tl-tier';
    const head = document.createElement('div');
    head.className = `tl-tier-head tl-tier--${tier}`;
    head.innerHTML = `<span class="tl-tier-key">${tier}</span><span class="tl-tier-count">${mons.length}</span>`;
    const grid = document.createElement('div');
    grid.className = 'tl-grid';
    grid.append(...mons.map(tlCard));
    sec.append(head, grid);
    frag.append(sec);
  }
  if (!frag.childNodes.length) {
    frag.append(Object.assign(document.createElement('p'), { className: 'muted', textContent: 'No mons match those filters.' }));
  }
  el.tlBody.replaceChildren(frag);
}

function tlCard(m) {
  const card = document.createElement('div');
  card.className = `tl-mon tl-mon--${m.tier}` + (m.drafted ? ' taken' : '');
  card.title = m.owner ? `${m.name}, drafted by ${m.owner}`
    : m.drafted ? `${m.name}, already drafted` : m.name;

  const img = document.createElement('img');
  img.className = 'tl-mon-img';
  img.alt = '';
  img.loading = 'lazy';
  applySprite(img, m);

  const name = document.createElement('div');
  name.className = 'tl-mon-name';
  name.textContent = m.name;

  const types = document.createElement('div');
  types.className = 'tl-mon-types';
  for (const t of [m.type1, m.type2]) {
    if (!t) continue;
    const chip = document.createElement('span');
    chip.className = `type-chip type--${t.toLowerCase()}`;
    chip.textContent = t;
    types.append(chip);
  }

  const bst = document.createElement('span');
  bst.className = 'tl-mon-bst';
  bst.textContent = `BST ${m.bst}`;

  card.append(img, name, types, bst);
  if (m.shift) card.append(tlShiftMark(m.shift));

  // If it's been drafted, show which coach holds it.
  if (m.owner) {
    const owner = document.createElement('div');
    owner.className = 'tl-mon-owner';
    owner.textContent = m.owner;
    owner.title = `Drafted by ${m.owner}`;
    linkCoach(owner, m.ownerCoachId, viewSeason);
    card.append(owner);
  }
  return card;
}

// ── schedule ─────────────────────────────────────────────────────────────
// The season's matchups. The signed-in coach's next game sits big at the top of
// the column, this week's other games under it, then future weeks; already-played
// games stack *above* the fold so you scroll up into history. Results aren't
// entered by hand, a coach pastes their Showdown replay and the server reads the
// winner and score off the battle log (see ScheduleApi / ReplayScorer).

let scheduleData = null;    // the viewed season's schedule
let currentSchedule = null; // the current season's, for the next matchup and the teambuilder

async function ensureSchedule() {
  const league = viewLeagueId();
  if (league == null) {
    el.schedScroll.replaceChildren(muted('No league yet, the schedule appears once a draft exists.'));
    return;
  }
  el.schedScroll.replaceChildren(muted('Loading…'));
  try {
    const res = await Auth.authFetch(`/api/leagues/${league}/schedule`);
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const data = await res.json();
    if (league !== viewLeagueId()) return; // a season change owns the tab
    scheduleData = data;
    if (league === leagueId) currentSchedule = data;
  } catch (e) {
    el.schedScroll.replaceChildren(muted(`Couldn't load the schedule, ${e.message}`));
    return;
  }
  renderSchedule();
  if (playoffsData) renderPlayoffs();
  refreshNextMatchup(); // a fresh schedule may change your next opponent
}

const muted = (text) => Object.assign(document.createElement('p'), { className: 'muted', textContent: text });

// Toggle: show every battle, or only the signed-in coach's. Re-renders in place.
let schedMineOnly = false;
if (el.schedMine) el.schedMine.onchange = () => { schedMineOnly = el.schedMine.checked; renderSchedule(); };

// ── spoiler collapse ─────────────────────────────────────────────────────
// A finished game hides its result behind a collapse: the two coaches, the week and
// the replay link stay visible, the score, the winner highlight and the per-mon
// scoresheet don't. Every game starts collapsed the moment it's finished, yours
// included, so scrolling the schedule can never spoil a battle you're about to
// watch. Which games you've opened is remembered per league + viewer in
// localStorage, so a re-login brings the same cards back open.
let schedOpen = new Set();   // ids of played matches the viewer has revealed
let schedOpenKey = null;

function schedOpenSet() {
  const key = `sched.open.${viewLeagueId() ?? 'x'}.${Auth.user()?.discordId ?? 'anon'}`;
  if (key !== schedOpenKey) {
    schedOpenKey = key;
    try {
      const raw = JSON.parse(localStorage.getItem(key) ?? '[]');
      schedOpen = new Set(Array.isArray(raw) ? raw : []);
    } catch { schedOpen = new Set(); } // private mode / corrupt value
  }
  return schedOpen;
}

function schedOpenSave() {
  try { localStorage.setItem(schedOpenKey, JSON.stringify([...schedOpen])); } catch { /* private mode */ }
}

// Forget ids that aren't finished games any more (the season was regenerated, or a
// replay was removed and the match went back to Pending). Keeps the stored set from
// growing, and means a match that gets re-reported comes back collapsed.
function schedOpenPrune(playedIds) {
  const open = schedOpenSet();
  let changed = false;
  for (const id of [...open]) if (!playedIds.has(id)) { open.delete(id); changed = true; }
  if (changed) schedOpenSave();
}

function renderSchedule() {
  const data = scheduleData;
  if (!data) return;

  // The "only my battles" toggle only makes sense once the coach has a team.
  const canFilter = data.myTeamId != null;
  if (el.schedFilterbar) el.schedFilterbar.hidden = !canFilter;

  const all = data.matches ?? [];
  // Prune against every match, not the filtered view, so the "only my battles"
  // toggle can't drop the open state of everyone else's games.
  schedOpenPrune(new Set(all.filter((m) => m.played).map((m) => m.id)));
  let matches = all.filter((m) => m.playoffRound == null);
  if (schedMineOnly && canFilter) matches = matches.filter((m) => m.mine);
  if (!matches.length) {
    // Empty either because the draft hasn't begun, or the "my battles" filter
    // matched nothing yet.
    el.schedScroll.replaceChildren(muted(
      schedMineOnly && canFilter ? 'None of your battles to show yet.' : 'No schedule yet, it appears once the draft starts.'));
    return;
  }

  const cur = data.currentWeek; // earliest week with an unplayed game, or null
  const byWeek = (a, b) => a.week - b.week;

  const played = matches.filter((m) => m.played).sort(byWeek);      // history (oldest → newest)
  const pending = matches.filter((m) => !m.played).sort(byWeek);
  // Your next game leads, whichever week it falls in.
  const myNext = pending.find((m) => m.mine) ?? null;
  const rest = pending.filter((m) => m !== myNext);
  const thisWeek = rest.filter((m) => m.week === cur);
  const future = rest.filter((m) => m.week !== cur);

  const frag = document.createDocumentFragment();

  // Past, smaller cards, yours a touch bigger. Stacked above the present anchor.
  if (played.length) {
    frag.append(schedHeading('Previous results'));
    for (const m of played) frag.append(matchCard(m, m.mine ? 'small-mine' : 'small'));
  }

  // The present: this is where we scroll to, so history sits off the top.
  const present = document.createElement('div');
  present.className = 'sched-present';
  present.id = 'sched-present';

  if (myNext) {
    present.append(schedHeading('Your next matchup'));
    present.append(matchCard(myNext, 'hero'));
  }
  if (thisWeek.length) {
    present.append(schedHeading(myNext ? 'Also this week' : 'This week'));
    for (const m of thisWeek) present.append(matchCard(m, m.mine ? 'mine' : 'normal'));
  }
  if (future.length) {
    present.append(schedHeading('Upcoming'));
    for (const m of future) present.append(matchCard(m, m.mine ? 'mine' : 'normal'));
  }
  if (!present.childNodes.length) present.append(muted('The season is complete, every game has been played.'));
  frag.append(present);

  el.schedScroll.replaceChildren(frag);

  // Land on the present, so already-played weeks sit above and require a scroll up.
  // The whole page scrolls now, so move the window to the present section, leaving
  // room for the sticky header + filter bar above it. Only when the schedule is the
  // visible tab, so a background (SignalR) refresh can't scroll another view.
  const view = document.getElementById('view-schedule');
  const anchor = document.getElementById('sched-present');
  if (anchor && view && !view.hidden) {
    // Reserve room for whatever stays stuck at the top when we land there: always
    // the filter bar, plus the header only where it's sticky (mobile); on desktop
    // the header scrolls away, so counting it would leave an extra gap.
    const header = document.querySelector('header');
    const headerStuck = header && getComputedStyle(header).position === 'sticky';
    const offset = (headerStuck ? header.offsetHeight : 0)
      + (el.schedFilterbar?.offsetHeight || 0) + 12;
    const top = anchor.getBoundingClientRect().top + window.scrollY - offset;
    window.scrollTo({ top: Math.max(0, top) });
  }
}

function schedHeading(text) {
  const h = document.createElement('div');
  h.className = 'sched-heading label';
  h.textContent = text;
  return h;
}

// The match deadline is stored as Sunday 23:59 UTC of its week. Render it in UTC
// so every viewer sees the same "Sun, Jul 20, 11:59 PM" regardless of their
// timezone (a local conversion could shift it off Sunday and off 11:59).
const DUE_FMT = {
  weekday: 'short', month: 'short', day: 'numeric',
  hour: 'numeric', minute: '2-digit', timeZone: 'UTC',
};

function matchCard(m, size) {
  // A finished game is collapsed until the viewer opens it (see schedOpenSet):
  // coaches, week and replay link only, no score, no winner colour, no scoresheet.
  const collapsed = m.played && !schedOpenSet().has(m.id);

  const card = document.createElement('div');
  card.className = `match match--${size}` + (m.mine ? ' match--is-mine' : '')
    + (collapsed ? ' match--collapsed' : '');

  const head = document.createElement('div');
  head.className = 'match-head';
  const wk = document.createElement('span');
  wk.className = 'match-week';
  wk.textContent = m.round ? `${m.round}, Game ${m.game}` : `Week ${m.week}`;
  head.append(wk);
  if (m.scheduledFor) {
    const when = document.createElement('span');
    when.className = 'match-when';
    when.textContent = 'Due by ' + new Date(m.scheduledFor).toLocaleString(undefined, DUE_FMT);
    head.append(when);
  }

  // Only an admin gets the edit/remove replay control.
  const canEdit = !!draft?.isAdmin;

  // home, score(+replay button), away, with the winner emphasised once played.
  // While collapsed nobody "won": the green winner name would give the game away.
  const homeWon = !collapsed && m.result === 'HomeWin';
  const awayWon = !collapsed && m.result === 'AwayWin';
  const row = document.createElement('div');
  row.className = 'match-row';
  row.append(
    teamSide(m.homeName, m.homeAvatar, m.homeTeamId === m.myTeamId, homeWon, 'home', m.homeCoachId),
    matchMiddle(m, card, canEdit, collapsed, () => reopenMatchCard(card, m, size)),
    teamSide(m.awayName, m.awayAvatar, m.awayTeamId === m.myTeamId, awayWon, 'away', m.awayCoachId),
  );
  card.append(head, row);

  // Played game: a compact per-mon stat strip under the score. Built only once
  // revealed, so a collapsed card carries no result in its DOM at all.
  if (m.played && !collapsed && m.battleStats?.length) card.append(battleStatsBlock(m));

  // Your own unplayed game: nothing to submit. Playing it on our Showdown server
  // reports the finished battle automatically (see /api/showdown/report).
  if (!m.played && m.mine) card.append(autoRecordNote());
  return card;
}

// Flip one finished game between hidden and revealed, remember the choice, and swap
// the card for a freshly built one in the same slot. A playoff game redraws the
// bracket instead, whose scores and later rounds follow what has been revealed.
function reopenMatchCard(card, m, size) {
  const open = schedOpenSet();
  if (open.has(m.id)) open.delete(m.id); else open.add(m.id);
  schedOpenSave();
  if (m.playoffRound != null) renderPlayoffs();
  else card.replaceWith(matchCard(m, size));
}

// Under a played match's score: a per-mon stat table for each team (home left, away
// right), scraped from the battle: whether the mon started (led), KOs, damage,
// crits, that-game presence, and non-self (ally) healing. A mon that was brought
// but never hit the field is greyed with all dashes; a plain 0 shows as a dash too.
const DASH = '–';
const dashNum = (v) => (v ? String(v) : DASH);
const dashPct = (v) => (v ? `${v}%` : DASH);

// [label, tooltip]. Full words, so the columns are self-explanatory.
const MSTAT_COLS = [
  ['Started', 'Led the battle (one of the openers, before turn 1)'],
  ['KOs', 'Opposing mons knocked out'],
  ['Faints', 'Times this mon was knocked out'],
  ['Damage', 'Damage dealt to opponents (% of an HP bar)'],
  ['Presence', 'Share of this game spent on the field'],
  ['Healing', 'HP restored to allies (self-healing not counted)'],
  ['Start Turn', 'First turn on the field'],
];

function battleStatsBlock(m) {
  const wrap = document.createElement('div');
  wrap.className = 'match-stats';
  wrap.append(
    battleStatsSide(m.battleStats.filter((s) => s.teamId === m.homeTeamId), m, 'home'),
    battleStatsSide(m.battleStats.filter((s) => s.teamId === m.awayTeamId), m, 'away'),
  );
  return wrap;
}

// A link to one team's captured build (the actual moves/items/EVs/Tera they brought)
// as Showdown / pokepaste text, or null when that side has no build stored. Sits
// under that team's scoresheet table. The build is stored verbatim, not interpreted.
function teamPasteLink(m, side) {
  const has = side === 'home' ? m.hasHomePaste : m.hasAwayPaste;
  if (!has) return null;
  const a = document.createElement('a');
  a.className = 'mstats-paste-link';
  a.href = `/matches/${m.id}/teams?team=${side}`;
  a.target = '_blank';
  a.rel = 'noopener';
  a.textContent = 'pokepaste';
  a.title = `${side === 'home' ? m.homeName : m.awayName}'s team, rendered with sprites, spread and moves (with the raw Showdown export)`;
  return a;
}

// No team-name caption here: the match-row above already names home (left) and away
// (right) in the same left/right positions these two stats tables sit, so a caption
// would just repeat the coach name.
function battleStatsSide(mons, m, side) {
  const col = document.createElement('div');
  col.className = 'mstats-side';

  const head = document.createElement('div');
  head.className = 'mstat mstat-head';
  head.append(Object.assign(document.createElement('span'), { className: 'mstat-mon' }));
  for (const [label, title] of MSTAT_COLS) {
    const h = document.createElement('span');
    h.className = 'mstat-h';
    h.textContent = label;
    h.title = title;
    head.append(h);
  }
  col.append(head, ...mons.map(monStatRow));

  // This team's build, linked under its own scoresheet.
  const link = teamPasteLink(m, side);
  if (link) col.append(link);
  return col;
}

function monStatRow(s) {
  const row = document.createElement('div');
  // The shared tier-fill standard (tier lip + wash). No --mine highlight here: the
  // schedule already flags your own matches (match--is-mine), so highlighting your
  // mons on top of that is noise. Benched mons are greyed via --out.
  row.className = `mstat tier-fill tier--${s.tier}${s.played ? '' : ' mstat--out'}`;

  const mon = document.createElement('div');
  mon.className = 'mstat-mon';
  const img = document.createElement('img');
  img.className = 'mstat-img';
  // No name column any more, so the sprite's tooltip is the mon's identity.
  img.alt = s.name; img.title = s.name; img.loading = 'lazy';
  applySprite(img, s);
  mon.append(img);
  // C-tier mons carry a rolled Tera type: show its symbol, greyed if the Tera
  // was never actually used in this battle.
  if (s.tera) {
    const t = teraIcon(s.tera);
    if (!s.teraUsed) { t.classList.add('tera-unused'); t.title = `Tera ${s.tera} (not used)`; }
    mon.append(t);
  }
  row.append(mon);

  // Started: a filled dot for the openers, a dash otherwise.
  const started = document.createElement('span');
  started.className = 'mstat-v';
  if (s.played && s.started) {
    started.textContent = '●';
    started.classList.add('mstat-started');
    started.title = 'Started';
  } else {
    started.textContent = DASH;
  }
  row.append(started);

  const cells = s.played
    ? [dashNum(s.kos), dashNum(s.faints), dashNum(s.dmg), dashPct(s.presence), dashNum(s.heal), dashNum(s.startTurn)]
    : [DASH, DASH, DASH, DASH, DASH, DASH];
  for (const c of cells) {
    const v = document.createElement('span');
    v.className = 'mstat-v';
    v.textContent = c;
    row.append(v);
  }
  return row;
}

// The note under a coach's own unplayed match. There's no link to paste: a game
// played against your opponent on our Showdown server is reported and scored on
// its own the moment it ends.
function autoRecordNote() {
  const p = document.createElement('p');
  p.className = 'match-autorecord';
  p.textContent = 'Just play this match against your opponent on our Showdown server and the result records automatically. No replay link to paste.';
  return p;
}

function teamSide(name, avatarUrl, isMe, won, which, coachId) {
  const side = document.createElement('div');
  side.className = `match-team match-team--${which}` + (won ? ' won' : '') + (isMe ? ' me' : '');

  const n = document.createElement('span');
  n.className = 'match-team-name';
  n.textContent = name;
  linkCoach(n, coachId, viewSeason);

  const inner = [n];
  if (isMe) {
    const you = document.createElement('span');
    you.className = 'match-you';
    you.textContent = 'you';
    inner.push(you);
  }

  // The coach's Discord avatar on the OUTER edge of their side (far left for home,
  // far right for away), so the username is pushed inward toward the centre score.
  // Coaches with no linked account (dummies) or a dead avatar URL fall back to a
  // silhouette icon, so every side has the same bubble.
  const av = avatarBubble(avatarUrl, 'match-team-avatar');
  if (which === 'home') side.append(av, ...inner);
  else side.append(...inner, av);
  return side;
}

// A round Discord avatar bubble. Falls back to a "<class>--blank" silhouette for a
// missing url (a dummy account) or an image that fails to load (an errored one).
function avatarBubble(url, className) {
  const span = document.createElement('span');
  span.className = className;
  if (url) {
    const img = document.createElement('img');
    img.src = url; img.alt = ''; img.loading = 'lazy';
    img.onerror = () => { img.remove(); span.classList.add(`${className}--blank`); };
    span.appendChild(img);
  } else {
    span.classList.add(`${className}--blank`);
  }
  return span;
}

// The centre of the score/players row: the score, plus a dynamic replay button
// (Watch for everyone; Edit/Remove admin-only, see canEdit) that toggles an inline
// watch/edit panel beneath the card.
function matchMiddle(m, card, canEdit, collapsed, onToggle) {
  const wrap = document.createElement('div');
  wrap.className = 'match-mid-wrap';

  const mid = document.createElement('div');
  mid.className = 'match-mid';
  if (collapsed) {
    // Hidden result: a placeholder in the score's place, so the card keeps its shape.
    mid.classList.add('match-mid--hidden');
    mid.textContent = '?';
    mid.title = 'Result hidden, open the game to see it';
  } else if (m.played && m.homeScore != null && m.awayScore != null) {
    mid.classList.add('match-score');
    mid.textContent = `${m.homeScore}–${m.awayScore}`;
  } else if (m.played) {
    mid.textContent = m.result === 'Draw' ? 'draw' : 'final';
  } else {
    mid.textContent = 'vs';
  }
  wrap.append(mid);

  // Combined both-teams paste, only as a fallback: when the game has builds but no
  // per-mon scoresheet to hang the per-team links under. Normally each team's build
  // links under its own stats table instead (see battleStatsSide / teamPasteLink).
  if (m.played && !collapsed && m.hasPaste && !m.battleStats?.length) {
    const paste = document.createElement('a');
    paste.className = 'match-paste-link';
    paste.href = `/matches/${m.id}/teams`;
    paste.target = '_blank';
    paste.rel = 'noopener';
    paste.textContent = 'pokepastes';
    paste.title = 'Both teams, rendered with sprites, spread and moves (with the raw Showdown export)';
    wrap.append(paste);
  }

  if (m.played) {
    const actions = document.createElement('div');
    actions.className = 'match-mid-actions';

    // Watch: a plain link to the replay, shown to EVERYONE (any trainer, not just
    // the two coaches in the match) whenever a replay exists.
    if (m.replayUrl) {
      const watch = document.createElement('a');
      watch.className = 'match-replay-link';
      watch.href = m.replayUrl;
      watch.target = '_blank';
      watch.rel = 'noopener';
      watch.textContent = 'Watch replay';
      actions.append(watch);
    }

    // Show/hide the result. Present on every finished game, so a spoiled card can
    // be closed again as easily as a hidden one is opened.
    const reveal = document.createElement('button');
    reveal.type = 'button';
    reveal.className = 'match-replay-btn match-reveal-btn';
    reveal.textContent = collapsed ? 'Show result' : 'Hide result';
    reveal.title = collapsed
      ? 'Reveal the score and scoresheet for this game'
      : 'Hide this game’s result again';
    reveal.onclick = onToggle;
    actions.append(reveal);

    // Edit/Add + Remove are only for a coach IN the match (or an admin).
    if (canEdit) {
      // Edit/Add: toggles the inline link editor beneath the card.
      const edit = document.createElement('button');
      edit.type = 'button';
      edit.className = 'match-replay-btn';
      edit.textContent = m.replayUrl ? 'Edit replay' : 'Add replay';
      let panel = null;
      edit.onclick = () => {
        if (!panel) {
          panel = replayForm(m, { prefill: m.replayUrl, submitLabel: 'Save link' });
          panel.hidden = true; // start hidden so this first click reveals it
          card.append(panel);
        }
        panel.hidden = !panel.hidden;
        edit.classList.toggle('open', !panel.hidden);
      };
      actions.append(edit);

      // Remove: drop the replay and return the match to Pending, the server backs
      // its result + stats out under the hood.
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'match-replay-btn match-remove';
      remove.textContent = 'Remove';
      remove.onclick = async () => {
        if (!confirm('Remove this replay? The match goes back to unplayed and its result + stats are backed out.')) return;
        remove.disabled = true;
        const res = await Auth.authFetch(`/api/matches/${m.id}/replay`, { method: 'DELETE' });
        if (res.ok) { resetStats(); await ensureSchedule(); }
        else { remove.disabled = false; showDraftError('Failed to remove the replay.'); }
      };
      actions.append(remove);
    }

    // Only take up space if there's actually something to show (a replay to watch
    // and/or the edit controls).
    if (actions.childNodes.length) wrap.append(actions);
  }
  return wrap;
}

function replayForm(m, opts = {}) {
  const form = document.createElement('form');
  form.className = 'replay-form';

  const input = document.createElement('input');
  input.type = 'url';
  input.className = 'replay-input';
  input.placeholder = 'Paste your Showdown replay link…';
  input.required = true;
  if (opts.prefill) input.value = opts.prefill;

  const btn = document.createElement('button');
  btn.type = 'submit';
  btn.className = 'replay-btn';
  btn.textContent = opts.submitLabel || 'Submit result';

  const msg = document.createElement('span');
  msg.className = 'replay-msg';

  form.onsubmit = async (e) => {
    e.preventDefault();
    btn.disabled = true;
    msg.className = 'replay-msg';
    msg.textContent = 'Reading replay…';
    const err = await postDraft(`/api/matches/${m.id}/replay`, { replayUrl: input.value.trim() });
    if (err) {
      btn.disabled = false;
      msg.className = 'replay-msg error';
      msg.textContent = err;
      return;
    }
    // The scoreboard fans out over SignalR, but refresh now so the submitter
    // sees their result without waiting on the round trip.
    await ensureSchedule();
  };

  // When editing an existing link, offer a Watch link right in the panel so the
  // coach/admin can check the replay before changing it.
  if (opts.watchUrl) {
    const watch = document.createElement('a');
    watch.className = 'match-replay-link replay-watch';
    watch.href = opts.watchUrl;
    watch.target = '_blank';
    watch.rel = 'noopener';
    watch.textContent = 'Watch replay';
    form.append(watch);
  }
  form.append(input, btn, msg);
  return form;
}

// ── playoffs ─────────────────────────────────────────────────────────────
// The single-elimination bracket (see Playoffs.cs), one column per round. Byes stay
// in round 1 as dimmed nodes so every later series sits level with its two feeders.
// Each node shows the series score with a chip per game linking its replay; clicking
// the matchup opens it in a dialog with a tab per game holding that game's schedule card.
// Results stay hidden game by game, sharing the schedule's reveal set, and the bracket
// shows only what the revealed games give away (see visibleBracket).

let playoffsData = null;
let playoffsView = null;
let playoffsOpen = null;
let playoffsGame = null;

const schedIsOpen = (id) => schedOpenSet().has(id);

// However the dialog closes (its button, the backdrop, Escape), the bracket alone is
// a new history entry; closes that come with a navigation record nothing new.
el.poSeries.onclose = () => {
  playoffsOpen = null;
  recordNav();
};
el.poRevealAll.onclick = () => {
  const open = schedOpenSet();
  for (const id of hiddenGames(playoffsData?.rounds, schedIsOpen)) open.add(id);
  schedOpenSave();
  renderPlayoffs();
};
el.poSeries.onclick = (e) => { if (e.target === el.poSeries) el.poSeries.close(); };

async function ensurePlayoffs() {
  const league = viewLeagueId();
  if (league == null) {
    el.poBracket.replaceChildren(muted('No league yet.'));
    return;
  }
  if (!playoffsData) el.poBracket.replaceChildren(muted('Loading…'));
  try {
    // The detail card comes from the schedule; ensureSchedule keeps a cached copy fresh.
    const [po, sched] = await Promise.all([
      Auth.authFetch(`/api/leagues/${league}/playoffs`),
      scheduleData ? null : Auth.authFetch(`/api/leagues/${league}/schedule`),
    ]);
    if (!po.ok) throw new Error(`Failed (${po.status})`);
    if (sched && !sched.ok) throw new Error(`Failed (${sched.status})`);
    const bracket = await po.json();
    const schedule = sched ? await sched.json() : null;
    if (league !== viewLeagueId()) return; // a season change owns the tab
    playoffsData = bracket;
    if (schedule) scheduleData = schedule;
  } catch (e) {
    el.poBracket.replaceChildren(muted(`Couldn't load the playoffs, ${e.message}`));
    return;
  }
  renderPlayoffs();
}

function renderPlayoffs() {
  const data = playoffsData;
  if (!data) return;
  el.poBar.hidden = !hiddenGames(data.rounds, schedIsOpen).length;
  if (!data.rounds.length) {
    el.poBracket.replaceChildren(muted('No playoff bracket yet.'));
    renderSeries();
    return;
  }

  playoffsView = visibleBracket(data.rounds, schedIsOpen);
  openPendingSeries();
  const frag = document.createDocumentFragment();
  for (const r of data.rounds) {
    const col = document.createElement('div');
    col.className = 'po-round';
    const slots = document.createElement('div');
    slots.className = 'po-slots';
    for (let i = 0; i < r.slots.length; i += 2) {
      const pair = document.createElement('div');
      pair.className = 'po-pair';
      pair.append(...r.slots.slice(i, i + 2).map((s) => playoffNode(playoffsView.get(seriesKey(r.round, s.index)), data.myTeamId)));
      slots.append(pair);
    }
    col.append(schedHeading(r.name), slots);
    frag.append(col);
  }
  el.poBracket.replaceChildren(frag);
  renderSeries();
}

// A series named by a history entry, opened once the bracket that holds it is shown.
let playoffsPending = null;
function openSeriesWhenShown(key) {
  playoffsPending = key;
  openPendingSeries();
}

function openPendingSeries() {
  if (!playoffsPending || !playoffsData || !playoffsView || currentView !== 'playoffs') return;
  if (playoffsView.get(playoffsPending)?.games.length) {
    openSeries(playoffsPending);
    recordNav({ replace: true });
  }
  playoffsPending = null;
}

function openSeries(key) {
  playoffsOpen = key;
  playoffsGame = null;
  renderSeries();
  if (!el.poSeries.open) el.poSeries.showModal();
}

// The open series' dialog: both sides with the series score, a tab per game, and
// the picked game's schedule card. Closes itself once the series is gone.
function renderSeries() {
  const v = playoffsView?.get(playoffsOpen);
  if (!v?.games.length) {
    if (el.poSeries.open) el.poSeries.close();
    return;
  }
  const myTeamId = playoffsData.myTeamId;
  const game = pickGame(v.games, playoffsGame, schedIsOpen);
  playoffsGame = game.game;

  const head = document.createElement('div');
  head.className = 'po-series-head';
  const close = Object.assign(document.createElement('button'), {
    type: 'button', className: 'po-series-close', textContent: '×', title: 'Close',
  });
  close.onclick = () => el.poSeries.close();
  head.append(Object.assign(document.createElement('div'), { className: 'label', textContent: v.round.name }), close);

  const sides = document.createElement('div');
  sides.className = 'po-sides';
  sides.append(
    playoffSide(v.home, 'TBD', v.homeWins, v.winnerTeamId, myTeamId),
    playoffSide(v.away, 'TBD', v.awayWins, v.winnerTeamId, myTeamId),
  );

  const tabs = document.createElement('div');
  tabs.className = 'po-tabs';
  tabs.setAttribute('role', 'tablist');
  for (const g of v.games) {
    const tab = Object.assign(document.createElement('button'), {
      type: 'button',
      className: 'po-game po-tab' + (g.result === 'Pending' ? ' po-game--next' : ''),
      textContent: gameLabel(g, schedIsOpen(g.matchId)),
    });
    tab.setAttribute('role', 'tab');
    tab.setAttribute('aria-selected', String(g === game));
    tab.onclick = () => { playoffsGame = g.game; renderSeries(); };
    tabs.append(tab);
  }

  const m = scheduleData?.matches?.find((x) => x.id === game.matchId);
  const body = document.createElement('div');
  body.className = 'po-series-body';
  body.setAttribute('role', 'tabpanel');
  if (m) body.append(matchCard(m, m.mine ? 'mine' : 'normal'));

  const panel = document.createElement('div');
  panel.className = 'po-series-panel';
  panel.append(head, sides, tabs, body);
  el.poSeries.replaceChildren(panel);
}

function playoffNode(v, myTeamId) {
  const node = document.createElement('div');
  const mine = myTeamId != null && (v.home?.teamId === myTeamId || v.away?.teamId === myTeamId);
  node.className = 'po-node' + (v.series.bye ? ' po-node--bye' : '') + (mine ? ' po-node--mine' : '');
  const sides = document.createElement('div');
  sides.className = 'po-sides';
  sides.append(
    playoffSide(v.home, 'TBD', v.homeWins, v.winnerTeamId, myTeamId),
    playoffSide(v.away, v.series.bye ? 'Bye' : 'TBD', v.awayWins, v.winnerTeamId, myTeamId),
  );
  node.append(sides);
  if (v.games.length) {
    const open = () => {
      openSeries(seriesKey(v.round.round, v.index));
      recordNav();
    };
    sides.setAttribute('role', 'button');
    sides.tabIndex = 0;
    sides.onclick = open;
    sides.onkeydown = (e) => {
      if (e.target !== sides || (e.key !== 'Enter' && e.key !== ' ')) return;
      e.preventDefault();
      open();
    };
    node.append(playoffGames(v.games));
  }
  return node;
}

function playoffGames(games) {
  const strip = document.createElement('div');
  strip.className = 'po-games';
  for (const g of games) {
    const link = g.result !== 'Pending' && g.replayUrl;
    const chip = document.createElement(link ? 'a' : 'span');
    chip.className = 'po-game' + (g.result === 'Pending' ? ' po-game--next' : '');
    chip.textContent = gameLabel(g, schedIsOpen(g.matchId));
    if (link) {
      chip.href = g.replayUrl;
      chip.target = '_blank';
      chip.rel = 'noopener';
      chip.title = `Watch game ${g.game}`;
    }
    strip.append(chip);
  }
  return strip;
}

function playoffSide(e, placeholder, wins, winnerTeamId, myTeamId) {
  const row = document.createElement('div');
  const won = e != null && e.teamId === winnerTeamId;
  row.className = 'po-side' + (won ? ' won' : winnerTeamId != null ? ' lost' : '')
    + (e != null && e.teamId === myTeamId ? ' me' : '');
  const seed = Object.assign(document.createElement('span'), { className: 'po-seed', textContent: e?.seed ?? '' });
  const av = avatarBubble(e?.avatar, 'match-team-avatar');
  av.classList.add('po-avatar');
  if (!e) av.style.visibility = 'hidden';
  const name = Object.assign(document.createElement('span'), { className: 'po-name', textContent: e?.name ?? placeholder });
  if (e) linkCoach(name, e.coachId, viewSeason);
  const sc = Object.assign(document.createElement('span'), { className: 'po-score', textContent: wins ?? '' });
  row.append(seed, av, name, sc);
  return row;
}

// Tabs marked data-admin show only to a real admin, never while viewing as
// someone else or as a visitor.
function isRealAdmin() {
  return !!Auth.user()?.isAdmin && !Auth.impersonator() && !Auth.isVisitor();
}

function isAdminView(name) {
  return !!document.querySelector(`.tab[data-admin][data-view="${name}"]`);
}

function syncAdminTabs() {
  const hidden = !isRealAdmin();
  for (const tab of document.querySelectorAll('.tab[data-admin]')) tab.hidden = hidden;
}

function showView(name) {
  if (isAdminView(name) && !isRealAdmin()) name = 'draft'; // a saved admin tab for anyone else
  closeTeam(); // a view switch drops the team overlay
  playoffsPending = null; // and a series a history entry was waiting to open
  closeTierFilters(); // and the mobile filter panel, so it doesn't linger open
  syncHeaderHeight(); // keep the sticky Filters button's offset correct
  for (const v of document.querySelectorAll('.view')) v.hidden = v.id !== `view-${name}`;
  currentView = name;
  setActiveTab(name);
  // The schedule tab pins the header to the top (desktop too, see style.css).
  document.body.classList.toggle('sched-view', name === 'schedule');
  try { localStorage.setItem('activeTab', name); } catch { /* private mode */ } // remember for next login
  if (name === 'tierlist') ensureTierList();
  if (name === 'tiershifts') ensureTierShifts();
  if (name === 'tiers') ensureTiers();
  if (name === 'schedule') ensureSchedule();
  if (name === 'playoffs') ensurePlayoffs();
  if (name === 'stats') ensureStats();
  if (name === 'scoreboard') ensureScoreboard();
  if (name === 'power') ensurePower();
  if (name === 'draftstats') ensureDraftStats();
  if (name === 'reroll') ensureReroll();
  if (name === 'draft') sizePicks();
}

// ── tiers editor ─────────────────────────────────────────────────────────
// Admin-only: every mon in the header season's pokedex with its tier and a
// segmented control to change it (an imported season lists but stays locked).
// Moves / Items swaps the list for the season's move and item bans, Legal or Banned.
// Rows are built once per season; search and the tier filter toggle `hidden`.

let tiersRows = null; // Map of pokedex id → { li, mon, key, buttons, busy }
let tiersSeason = CURRENT_SEASON; // the season selection the rows are for
let tiersRequest = 0;
const tiersPicked = new Set();

const BAN_KINDS = [
  { kind: 'move', key: 'moves', title: 'Moves' },
  { kind: 'item', key: 'items', title: 'Items' },
];
const BAN_CHOICES = [
  { banned: false, label: 'Legal' },
  { banned: true, label: 'Banned' },
];
const ITEM_ICON_SHEET = 'https://play.pokemonshowdown.com/sprites/itemicons-sheet.png';
const ITEM_ICON_SIZE = 24;
const ITEM_ICON_COLUMNS = 16;

let tiersMode = 'mons';
let bansRows = null; // array of { li, entry, kind, key, buttons, busy }
let bansSeason = CURRENT_SEASON; // the season selection the rows are for
let bansEditable = false;
let bansRequest = 0;

function resetTiers() {
  tiersRows = null;
  tiersRequest++;
  el.tiersList.replaceChildren();
  bansRows = null;
  bansRequest++;
  el.bansBody.replaceChildren();
}

function tiersPaint(row) {
  row.li.className = tiersRowClass(row.mon.tier);
  for (const [tier, b] of row.buttons) {
    b.setAttribute('aria-pressed', String(tier === row.mon.tier));
    b.disabled = tiersChoiceDisabled(row.mon, tier);
  }
}

function tiersBuildRow(mon) {
  const li = document.createElement('li');
  li.dataset.id = mon.id;
  const img = document.createElement('img');
  img.className = 'mon-img';
  img.alt = '';
  img.loading = 'lazy';
  applySprite(img, mon);
  const name = Object.assign(document.createElement('span'), { className: 'tiers-name', textContent: mon.name });
  const seg = document.createElement('div');
  seg.className = 'tiers-seg';
  const buttons = new Map();
  for (const c of TIER_CHOICES) {
    const b = document.createElement('button');
    b.type = 'button';
    b.dataset.tier = c.value;
    b.textContent = c.label;
    buttons.set(c.value, b);
    seg.append(b);
  }
  li.append(img, name, seg);
  const row = { li, mon, key: tiersSearchKey(mon.name), buttons, busy: false };
  tiersPaint(row);
  return row;
}

async function ensureTiers() {
  if (tiersMode === 'bans') return ensureBans();
  if (tiersRows != null) return;
  const request = ++tiersRequest;
  const season = viewSeason;
  el.tiersList.replaceChildren(Object.assign(document.createElement('li'), { className: 'muted', textContent: 'Loading…' }));
  try {
    const res = await Auth.authFetch(pokedexPath(season));
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const mons = await res.json();
    if (request !== tiersRequest) return; // a newer selection owns the tab
    const rows = new Map(mons.map((m) => [m.id, tiersBuildRow(m)]));
    el.tiersList.replaceChildren(...[...rows.values()].map((r) => r.li));
    tiersRows = rows;
    tiersSeason = season;
    tiersFilter();
  } catch (e) {
    if (request === tiersRequest) el.tiersList.replaceChildren(Object.assign(document.createElement('li'), { className: 'muted', textContent: `Couldn't load the tiers, ${e.message}` }));
  }
}

function tiersFilter() {
  if (tiersRows == null) return;
  const terms = tiersSearchTerms(el.tiersSearch.value);
  for (const r of tiersRows.values())
    r.li.hidden = !tiersMatches(r.key, terms) || !tiersTierMatches(r.mon.tier, tiersPicked);
}

function tiersBuildFilter() {
  el.tiersFilter.replaceChildren(...TIER_CHOICES.map((c) => {
    const b = document.createElement('button');
    b.type = 'button';
    if (POOL_TIERS.includes(c.value)) b.className = `tier--${c.value}`;
    b.dataset.tier = c.value;
    b.textContent = c.label;
    b.setAttribute('aria-pressed', 'false');
    return b;
  }));
}

function tiersToggle(b) {
  const tier = b.dataset.tier;
  const on = !tiersPicked.has(tier);
  if (on) tiersPicked.add(tier);
  else tiersPicked.delete(tier);
  b.setAttribute('aria-pressed', String(on));
  tiersFilter();
}

async function tiersChoose(row, tier) {
  if (row.busy || tier === row.mon.tier || tiersChoiceDisabled(row.mon, tier)) return;
  row.busy = true;
  const season = tiersSeason;
  try {
    const res = await Auth.authFetch(pokedexEntryPath(row.mon.id, season), {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ tier }),
    });
    if (!res.ok) return;
    row.mon = await res.json();
    tiersPaint(row);
    poolBySeason.delete(season); // the tier list re-fetches the changed pool
    if (season === viewSeason) poolCache = null;
  } catch { /* the row keeps its old tier */ }
  finally { row.busy = false; }
}

tiersBuildFilter();

function itemIcon(sprite) {
  const icon = document.createElement('span');
  icon.className = 'ban-icon';
  if (sprite != null) {
    const x = (sprite % ITEM_ICON_COLUMNS) * ITEM_ICON_SIZE;
    const y = Math.floor(sprite / ITEM_ICON_COLUMNS) * ITEM_ICON_SIZE;
    icon.style.backgroundImage = `url(${ITEM_ICON_SHEET})`;
    icon.style.backgroundPosition = `-${x}px -${y}px`;
  }
  return icon;
}

function bansPaint(row) {
  for (const [banned, b] of row.buttons) {
    b.setAttribute('aria-pressed', String(banned === row.entry.banned));
    b.disabled = !bansEditable;
  }
}

function bansBuildRow(kind, entry) {
  const li = document.createElement('li');
  li.className = 'tiers-row tier-entry';
  const name = Object.assign(document.createElement('span'), { className: 'tiers-name', textContent: entry.name });
  const seg = document.createElement('div');
  seg.className = 'tiers-seg';
  const buttons = new Map();
  for (const c of BAN_CHOICES) {
    const b = document.createElement('button');
    b.type = 'button';
    b.textContent = c.label;
    buttons.set(c.banned, b);
    seg.append(b);
  }
  if (kind === 'item') li.append(itemIcon(entry.sprite));
  li.append(name, seg);
  const row = { li, entry, kind, key: tiersSearchKey(entry.name), buttons, busy: false };
  for (const [banned, b] of buttons) b.onclick = () => bansChoose(row, banned);
  bansPaint(row);
  return row;
}

async function bansChoose(row, banned) {
  if (row.busy || banned === row.entry.banned || !bansEditable) return;
  row.busy = true;
  const season = bansSeason;
  try {
    const res = await Auth.authFetch(banPath(row.kind, row.entry.id, season), {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ banned }),
    });
    if (!res.ok) return;
    row.entry = { ...row.entry, ...(await res.json()) };
    bansPaint(row);
  } catch { /* the row keeps its old state */ }
  finally { row.busy = false; }
}

function bansFilter() {
  if (bansRows == null) return;
  const terms = tiersSearchTerms(el.tiersSearch.value);
  for (const r of bansRows) r.li.hidden = !tiersMatches(r.key, terms);
}

function renderBans(data) {
  bansEditable = !!data.editable;
  bansRows = [];
  const cols = [];
  for (const { kind, key, title } of BAN_KINDS) {
    const rows = data[key].map((entry) => bansBuildRow(kind, entry));
    bansRows.push(...rows);
    const col = document.createElement('section');
    col.className = 'bans-col';
    const list = document.createElement('ul');
    list.className = 'tiers-list';
    list.append(...rows.map((r) => r.li));
    col.append(Object.assign(document.createElement('div'), { className: 'label', textContent: title }), list);
    cols.push(col);
  }
  el.bansBody.replaceChildren(...cols);
  bansFilter();
}

async function ensureBans() {
  if (bansRows != null) return;
  const request = ++bansRequest;
  const season = viewSeason;
  const body = el.bansBody;
  body.replaceChildren(muted('Loading…'));
  try {
    const res = await Auth.authFetch(bansPath(season));
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const data = await res.json();
    if (request !== bansRequest) return;
    bansSeason = season;
    renderBans(data);
  } catch (e) {
    if (request === bansRequest) body.replaceChildren(muted(`Couldn't load the bans, ${e.message}`));
  }
}

function setTiersMode(mode) {
  tiersMode = mode;
  for (const b of el.tiersModes.children) b.setAttribute('aria-pressed', String(b.dataset.mode === mode));
  el.tiersFilter.hidden = mode !== 'mons';
  el.tiersList.hidden = mode !== 'mons';
  el.bansBody.hidden = mode !== 'bans';
  ensureTiers();
}

el.tiersSearch.addEventListener('input', () => {
  tiersFilter();
  bansFilter();
});
el.tiersModes.addEventListener('click', (e) => {
  const b = e.target.closest?.('button[data-mode]');
  if (b && b.dataset.mode !== tiersMode) setTiersMode(b.dataset.mode);
});
el.tiersFilter.addEventListener('click', (e) => {
  const b = e.target.closest?.('button[data-tier]');
  if (b) tiersToggle(b);
});
el.tiersList.addEventListener('click', (e) => {
  const b = e.target.closest?.('button[data-tier]');
  const li = b?.closest('li');
  const row = li && tiersRows?.get(Number(li.dataset.id));
  if (row) tiersChoose(row, b.dataset.tier);
});

// ── stats page ───────────────────────────────────────────────────────────
// A sortable league-wide table of accrued battle stats (scraped from replays),
// one row per drafted mon, with a couple of derived columns. The season,
// regular-season and playoff filters refetch; tier, trainer and Combine work on
// the loaded rows. Headers past the frozen ones drag to reorder.

let statsData = null;
const statsCache = new Map(); // statsKey(filter) → rows
let statsSeasons = null;
let seasonsStale = true;
let statsRequest = 0;
const DEFAULT_STATS_SORT = { key: 'plusminus', dir: -1 };
let statsSort = DEFAULT_STATS_SORT;
let statsFilter = { ...DEFAULT_STATS_FILTER };
let statsFiltersWired = false;

function resetStats() {
  statsData = null;
  statsCache.clear();
  seasonsStale = true;
}

const STAT_COLS = [
  { key: 'pokemon', label: 'Pokémon', tip: 'The drafted Pokémon (row tinted by draft tier).' },
  { key: 'trainer', label: 'Trainer', text: (r) => r.trainer, tip: 'The coach who drafted it.' },
  { key: 'season', label: 'Season', text: seasonLabel, tip: 'The season it was used in (every season, when combined).' },
  { key: 'gp', label: 'GP', num: true, tip: 'Games this mon was brought to.' },
  { key: 'presence', label: 'Season Pres.', num: true, fmt: (v) => `${Math.round(v * 100)}%`,
    tip: "Field turns ÷ team's total turns across the season. Games it skipped count as absence, rewarding usage. Teammates sum to 100% (singles) or 200% (doubles)." },
  { key: 'gamePresence', label: 'Game Pres.', num: true, fmt: (v) => `${Math.round(v * 100)}%`,
    tip: 'Of only the games it played, the share of turns it stayed on the field. Independent of usage.' },
  { key: 'k', label: 'KOs', num: true, tip: 'Opposing Pokémon knocked out.' },
  { key: 'd', label: 'Faints', num: true, tip: 'Times this mon was knocked out.' },
  { key: 'allyKos', label: 'Ally KOs', num: true, tip: 'Own teammates this mon knocked out (friendly fire, or handing over a damaging item that finished them).' },
  { key: 'selfKos', label: 'Self-KOs', num: true, tip: 'Times this mon took itself down, no enemy or ally credited (Explosion, Final Gambit, self-damage).' },
  { key: 'plusminus', label: '+/−', num: true, fmt: (v) => (v > 0 ? `+${v}` : `${v}`), tip: 'KOs minus Faints.' },
  { key: 'record', label: 'W–L', num: true, text: (r) => `${r.w}–${r.l}`, tip: 'Record of games it played.' },
  { key: 'winrate', label: 'Win%', num: true, tieByGp: true, fmt: (v) => `${Math.round(v * 100)}%`,
    tip: 'Win rate over games played; ties break on games played.' },
  { key: 'ratio', label: 'Dmg ratio', num: true, fmt: (v) => v.toFixed(2),
    tip: 'Damage dealt vs taken, smoothed as (dealt+1)/(taken+1) so it never divides by zero.' },
  { key: 'dealt', label: 'Dealt%', num: true, fmt: (v) => Math.round(v),
    tip: 'Damage dealt to opponents (direct + indirect), cumulative % of an HP bar.' },
  { key: 'dealtDirect', label: 'Dealt·dir%', num: true, fmt: (v) => Math.round(v),
    tip: 'Direct damage to opponents (your moves landing), cumulative %.' },
  { key: 'dealtIndirect', label: 'Dealt·ind%', num: true, fmt: (v) => Math.round(v),
    tip: 'Indirect damage to opponents (hazards, poison/burn, Rocky Helmet, Leech Seed), cumulative %.' },
  { key: 'allyDmg', label: 'Ally dmg%', num: true, fmt: (v) => Math.round(v),
    tip: 'Friendly-fire damage dealt to your own allies (spread moves catching an ally), cumulative % of an HP bar.' },
  { key: 'taken', label: 'Taken%', num: true, fmt: (v) => Math.round(v),
    tip: 'Damage taken from others (direct + indirect), excluding self, cumulative %.' },
  { key: 'takenDirect', label: 'Taken·dir%', num: true, fmt: (v) => Math.round(v),
    tip: 'Direct damage taken (opposing moves landing), cumulative %.' },
  { key: 'takenIndirect', label: 'Taken·ind%', num: true, fmt: (v) => Math.round(v),
    tip: 'Indirect damage taken (opposing hazards, status, weather), cumulative %.' },
  { key: 'takenSelf', label: 'Self-dmg%', num: true, fmt: (v) => Math.round(v),
    tip: 'Self-inflicted damage (recoil, Life Orb, own status, confusion, crash, HP-cost moves), cumulative %. Excluded from Taken.' },
  { key: 'heal', label: 'Heal%', num: true, fmt: (v) => Math.round(v),
    tip: 'HP restored to itself plus allies, cumulative % of an HP bar.' },
  { key: 'recovered', label: 'Self-heal%', num: true, fmt: (v) => Math.round(v),
    tip: 'HP restored to itself (Recover, Roost, Leftovers, drain), cumulative %.' },
  { key: 'healed', label: 'Ally-heal%', num: true, fmt: (v) => Math.round(v),
    tip: 'HP restored to allies (Life Dew, Pollen Puff, Grassy Terrain), cumulative %.' },
  { key: 'enemyHeal', label: 'Foe heal%', num: true, fmt: (v) => Math.round(v),
    tip: 'HP restored to opposing Pokémon (Heal Pulse on a foe, your Grassy Terrain topping them up), cumulative % of an HP bar.' },
  { key: 'crits', label: 'Crits', num: true, tip: 'Critical hits landed.' },
  { key: 'starts', label: 'Starts', num: true, tip: 'Games this mon led (thrown out first).' },
  { key: 'startTurnAvg', label: 'Start Turn Avg', num: true, lowFirst: true, tieByGp: true, fmt: (v) => (v == null ? DASH : v.toFixed(1)),
    tip: 'Average first turn on the field, over the games it entered. A lead is 1. Lowest first; ties break on games played.' },
  { key: 'finishes', label: 'Finished', num: true, tip: 'Games this mon was still standing (not fainted) at the end.' },
  { key: 'playoffApps', label: 'Playoffs', num: true, text: (r) => honourText(r, 'playoffApps') ?? DASH, note: (r) => unsettledNote(r, 'playoffApps'),
    tip: 'Seasons it was brought into a playoff game. A dash or + marks a season still open or missing a replay.' },
  { key: 'finalsApps', label: 'Finals', num: true, text: (r) => honourText(r, 'finalsApps') ?? DASH, note: (r) => unsettledNote(r, 'finalsApps'),
    tip: 'Seasons it was brought into a game of the final.' },
  { key: 'championships', label: 'Championships', num: true, text: (r) => honourText(r, 'championships') ?? DASH, note: (r) => unsettledNote(r, 'championships'),
    tip: 'Seasons it played in the final its team won.' },
  { key: 'place', label: 'Highest Placement', num: true, lowFirst: true, text: (r) => placeText(r) ?? DASH, note: (r) => unsettledNote(r, 'place'),
    tip: "Its team's best regular-season finish." },
];

// The Pokémon and Trainer columns stay frozen at the left; the rest reorder.
const FROZEN_STAT_KEYS = ['pokemon', 'trainer'];
const MOVABLE_STAT_COLS = STAT_COLS.filter((c) => !FROZEN_STAT_KEYS.includes(c.key));
const DEFAULT_STAT_ORDER = MOVABLE_STAT_COLS.map((c) => c.key);
let statsColumnOrder = DEFAULT_STAT_ORDER;

function resetStatsView() {
  statsFilter = { ...DEFAULT_STATS_FILTER, season: viewSeason };
  statsSort = DEFAULT_STATS_SORT;
  statsColumnOrder = DEFAULT_STAT_ORDER;
  ensureStats();
}

async function ensureStats() {
  const body = $('stats-body');
  const request = ++statsRequest;
  try {
    await ensureSeasons();
    const key = statsKey(statsFilter);
    if (!statsCache.has(key) && !anyGames(statsFilter)) statsCache.set(key, []);
    if (!statsCache.has(key)) {
      body.innerHTML = '<p class="muted">Loading…</p>';
      const res = await Auth.authFetch(statsPath(statsFilter));
      if (!res.ok) throw new Error(`Failed (${res.status})`);
      statsCache.set(key, (await res.json()).map(statsRow));
    }
    if (request !== statsRequest) return; // a newer filter change owns the table
    statsData = statsCache.get(key);
    wireStatsFilters();
    renderStats();
  } catch (e) {
    if (request !== statsRequest) return;
    body.replaceChildren(Object.assign(document.createElement('p'), {
      className: 'muted', textContent: `Couldn't load stats, ${e.message}`,
    }));
  }
}

// The season list (/api/seasons), fetched again after anything that may change it.
async function ensureSeasons() {
  if (seasonsStale) await loadSeasons();
  return statsSeasons;
}

// Fills the Stats and Draft Stats Season dropdowns: the current season, each past
// one, then All. One fetch fills both.
async function loadSeasons() {
  const res = await Auth.authFetch('/api/seasons');
  if (!res.ok) throw new Error(`Failed (${res.status})`);
  statsSeasons = await res.json();
  seasonsStale = false;
  const options = seasonOptions(statsSeasons);
  const known = (season) => options.some((o) => o.value === season);
  if (!known(statsFilter.season)) statsFilter.season = CURRENT_SEASON;
  if (!known(draftStatsSeason)) draftStatsSeason = CURRENT_SEASON;
  for (const id of ['stats-filter-season', 'draftstats-filter-season'])
    $(id).replaceChildren(...options.map((o) => new Option(o.label, o.value)));
}

function statsRow(r) {
  return {
    ...r,
    dexNumber: r.dex,
    // Damage to opponents (dealt*) and ally-healing (healed) come straight from
    // the API. Friendly-fire damage and enemy-healing are their own columns now,
    // never folded into the opponent columns.
    allyDmg: (r.dealtAllyDirect || 0) + (r.dealtAllyIndirect || 0),
    enemyHeal: r.healedEnemy || 0,
    heal: r.recovered + r.healed, // total HP restored: to itself + to allies
    ratio: (r.dealt + 1) / (r.taken + 1), // (dealt+1)/(taken+1) smoothing, no infinity
    // Derived: +/− is KOs minus faints; win rate over games with a result.
    plusminus: r.k - r.d,
    winrate: (r.w + r.l) ? r.w / (r.w + r.l) : 0,
    // Season presence: turns on the field ÷ the team's total battle turns (all
    // games). Game presence: ÷ the turns of only the games it actually played.
    presence: r.teamTurns > 0 ? r.activeTurns / r.teamTurns : 0,
    gamePresence: r.playedTurns > 0 ? r.activeTurns / r.playedTurns : 0,
    startTurnAvg: startTurnAverage(r),
  };
}

const TIER_RANK = { S: 0, A: 1, B: 2, C: 3 };

function statsSeasonIds() {
  return (statsSeasons || []).map((s) => s.id);
}

function statsCombined() {
  return statsFilter.combine && statsFilter.season === ALL_SEASONS;
}

function statVal(r, key, seasonIds) {
  if (key === 'season') return seasonSortValue(r, seasonIds);
  if (key === 'record') return r.w + r.l; // sort the W–L column by games decided
  if (key === 'tier') return TIER_RANK[r.tier] ?? 9; // group S→A→B→C, not alphabetical
  return r[key];
}

// Fills the Trainer dropdown from the loaded rows and, once, wires the filters:
// season and games refetch; tier, trainer and Combine re-render. Called after
// every load; the listeners attach only the first time. With no games chosen
// there are no rows, so the Trainer dropdown keeps its last list and pick.
function wireStatsFilters() {
  const trainerSel = $('stats-filter-trainer');
  if (anyGames(statsFilter)) {
    const trainers = [...new Set(statsData.map((r) => r.trainer))].sort((a, b) => a.localeCompare(b));
    trainerSel.replaceChildren(new Option('All', 'all'), ...trainers.map((t) => new Option(t, t)));
    // Keep the current pick if it still exists, else fall back to All.
    if (!trainers.includes(statsFilter.trainer)) statsFilter.trainer = 'all';
  }
  trainerSel.value = statsFilter.trainer;
  $('stats-filter-tier').value = statsFilter.tier;
  $('stats-filter-season').value = statsFilter.season;
  $('stats-filter-regular').checked = statsFilter.regular;
  $('stats-filter-playoffs').checked = statsFilter.playoffs;
  $('stats-filter-combine').checked = statsFilter.combine;
  syncCombineToggle();

  if (statsFiltersWired) return;
  statsFiltersWired = true;
  $('stats-filter-season').addEventListener('change', (e) => {
    statsFilter.season = e.target.value;
    syncCombineToggle();
    ensureStats();
  });
  $('stats-filter-combine').addEventListener('change', (e) => { statsFilter.combine = e.target.checked; renderStats(); });
  $('stats-filter-regular').addEventListener('change', (e) => { statsFilter.regular = e.target.checked; ensureStats(); });
  $('stats-filter-playoffs').addEventListener('change', (e) => { statsFilter.playoffs = e.target.checked; ensureStats(); });
  $('stats-reset').addEventListener('click', resetStatsView);
  $('stats-filter-tier').addEventListener('change', (e) => { statsFilter.tier = e.target.value; renderStats(); });
  trainerSel.addEventListener('change', (e) => { statsFilter.trainer = e.target.value; renderStats(); });
}

function syncCombineToggle() {
  $('stats-filter-combine').closest('label').hidden = statsFilter.season !== ALL_SEASONS;
}

function renderStats() {
  const body = $('stats-body');
  const combined = statsCombined();
  if (combined && statsSort.key === 'trainer') statsSort = DEFAULT_STATS_SORT;
  const { key, dir } = statsSort;
  const byTier = (r) => statsFilter.tier === 'all' || r.tier === statsFilter.tier;
  const narrowed = statsData.filter((r) =>
    (combined || byTier(r)) &&
    (statsFilter.trainer === 'all' || r.trainer === statsFilter.trainer));
  const seasonIds = statsSeasonIds();
  const filtered = combined ? combineByPokemon(narrowed, seasonIds).map(statsRow).filter(byTier) : narrowed;
  const frozen = STAT_COLS.filter((c) => FROZEN_STAT_KEYS.includes(c.key) && !(combined && c.key === 'trainer'));
  const columns = [...frozen, ...orderColumns(MOVABLE_STAT_COLS, statsColumnOrder)];
  const tieByGp = STAT_COLS.find((c) => c.key === key)?.tieByGp;
  const rows = filtered.sort((a, b) => {
    const av = statVal(a, key, seasonIds), bv = statVal(b, key, seasonIds);
    if (av == null || bv == null) return (av == null) - (bv == null);
    let cmp = dir * (typeof av === 'string' ? av.localeCompare(bv) : av - bv);
    if (cmp === 0 && tieByGp) cmp = b.gp - a.gp;
    return cmp;
  });

  const total = !combined ? statsData.length
    : combineByPokemon(statsData, seasonIds).length;
  $('stats-summary').textContent = total !== filtered.length
    ? `${filtered.length} of ${total} mons · sort by any column`
    : `${total} mons · sort by any column`;

  const table = document.createElement('table');
  table.className = 'stats-table' + (combined ? ' stats-table--combined' : '');

  const thead = document.createElement('thead');
  const hr = document.createElement('tr');
  // A leading icon-only column (blank header) that stays frozen on mobile while the
  // Pokémon name + Trainer un-pin; clicking it sorts by Pokémon like the name column.
  const iconTh = document.createElement('th');
  iconTh.className = 'stats-icon-h';
  iconTh.title = 'Sort by Pokémon';
  if (key === 'pokemon') iconTh.classList.add('sorted');
  iconTh.onclick = () => {
    statsSort = statsSort.key === 'pokemon'
      ? { key: 'pokemon', dir: -statsSort.dir }
      : { key: 'pokemon', dir: 1 };
    renderStats();
  };
  hr.append(iconTh);
  for (const c of columns) {
    const th = document.createElement('th');
    th.textContent = c.label + (c.key === key ? (dir < 0 ? ' ▾' : ' ▴') : '');
    if (c.tip) th.title = c.tip;
    if (c.num) th.classList.add('num');
    else if (c.key !== 'pokemon') th.classList.add('stats-text');
    if (c.key === key) th.classList.add('sorted');
    th.onclick = () => {
      statsSort = statsSort.key === c.key
        ? { key: c.key, dir: -statsSort.dir }
        : { key: c.key, dir: c.num && !c.lowFirst ? -1 : 1 };
      renderStats();
    };
    if (!FROZEN_STAT_KEYS.includes(c.key)) wireColumnDrag(th, c.key);
    hr.append(th);
  }
  thead.append(hr);
  table.append(thead);

  const tbody = document.createElement('tbody');
  for (const r of rows) {
    const tr = document.createElement('tr');
    // Rows use the default zebra; the draft tier colours only the frozen columns
    // (via --tc from tier--X). A mon on the signed-in coach's own team bolds its
    // Pokémon + Trainer text instead of getting a background wash.
    tr.className = `stats-row tier--${r.tier}` + (r.mine ? ' stats-row--mine' : '');

    // The sprite is its own cell so it can stay frozen on mobile while the name and
    // Trainer scroll away; the name and Trainer follow in separate cells.
    const icon = document.createElement('td');
    icon.className = 'stats-icon';
    const img = document.createElement('img');
    img.className = 'stats-sprite'; img.alt = ''; img.loading = 'lazy'; applySprite(img, r);
    icon.append(img);
    tr.append(icon);

    const mon = document.createElement('td');
    mon.className = 'stats-name-cell';
    const nm = document.createElement('span');
    nm.className = 'stats-name'; nm.textContent = r.pokemon;
    mon.append(nm);
    tr.append(mon);

    for (const c of columns.slice(1)) {
      const td = document.createElement('td');
      td.className = c.num ? 'num' : c.key === 'trainer' ? 'stats-text stats-trainer' : 'stats-text';
      const text = c.text ? c.text(r) : c.fmt ? c.fmt(r[c.key]) : r[c.key];
      if (c.key === 'trainer' && r.coachId != null) {
        const who = Object.assign(document.createElement('span'), { textContent: text });
        td.append(linkCoach(who, r.coachId, seasonOfLeague(r.seasonId, currentLeagueId())));
      } else {
        td.textContent = text;
      }
      if (c.note) td.title = c.note(r);
      tr.append(td);
    }
    tbody.append(tr);
  }
  table.append(tbody);
  body.replaceChildren(table);
}

// Dragging a movable header sideways moves its column; a press that never travels
// stays a click, which sorts. A mouse drags at once, a finger after a hold, so a
// quick swipe still scrolls the table. Headers' centres are read when the drag
// starts, before the dragged one is moved.
const COLUMN_DRAG_START_PX = 6;
const COLUMN_TOUCH_HOLD_MS = 350;
const TOUCH_POINTER = 'touch';
const PRIMARY_BUTTON = 0;
const DROP_BEFORE = 'stats-drop--before';
const DROP_AFTER = 'stats-drop--after';
const DRAGGING_COLUMN = 'stats-col--dragging';

function wireColumnDrag(th, key) {
  th.classList.add('stats-movable');
  th.dataset.col = key;
  let press = null;
  const headers = () => [...th.parentNode.querySelectorAll('.stats-movable')];
  const clearMarks = () => {
    for (const header of headers()) header.classList.remove(DROP_BEFORE, DROP_AFTER);
  };
  const end = () => {
    clearTimeout(press?.timer);
    clearMarks();
    th.classList.remove(DRAGGING_COLUMN);
    th.style.transform = '';
    press = null;
  };
  const begin = () => {
    press.dragging = true;
    press.centres = headers().map((header) => {
      const rect = header.getBoundingClientRect();
      return rect.left + rect.width / 2;
    });
    th.setPointerCapture?.(press.pointerId);
    th.classList.add(DRAGGING_COLUMN);
  };
  const slotAt = (x) => dropSlot(press.centres, x);
  const markSlot = (slot) => {
    clearMarks();
    const order = headers();
    const from = order.indexOf(th);
    if (slot === from || slot === from + 1) return;
    if (slot < order.length) order[slot].classList.add(DROP_BEFORE);
    else order[order.length - 1].classList.add(DROP_AFTER);
  };
  const swallowNextClick = () => {
    const swallow = (event) => event.stopPropagation();
    window.addEventListener('click', swallow, { capture: true, once: true });
    setTimeout(() => window.removeEventListener('click', swallow, { capture: true }));
  };

  th.addEventListener('pointerdown', (e) => {
    if (e.button !== PRIMARY_BUTTON || press) return;
    press = { pointerId: e.pointerId, x: e.clientX, held: e.pointerType !== TOUCH_POINTER, dragging: false, timer: null };
    if (!press.held) {
      press.timer = setTimeout(() => {
        press.held = true;
        begin();
      }, COLUMN_TOUCH_HOLD_MS);
    }
  });
  th.addEventListener('pointermove', (e) => {
    if (!press || e.pointerId !== press.pointerId) return;
    const dx = e.clientX - press.x;
    if (!press.held) {
      if (Math.abs(dx) > COLUMN_DRAG_START_PX) end();
      return;
    }
    if (!press.dragging) {
      if (Math.abs(dx) < COLUMN_DRAG_START_PX) return;
      begin();
    }
    th.style.transform = `translateX(${dx}px)`;
    markSlot(slotAt(e.clientX));
  });
  th.addEventListener('pointerup', (e) => {
    if (!press || e.pointerId !== press.pointerId) return;
    if (!press.dragging) {
      end();
      return;
    }
    const slot = slotAt(e.clientX);
    const order = headers().map((header) => header.dataset.col);
    end();
    swallowNextClick();
    statsColumnOrder = moveColumn(order, key, slot);
    renderStats();
  });
  th.addEventListener('pointercancel', () => {
    if (press) end();
  });
  th.addEventListener('touchmove', (e) => {
    if (press?.dragging) e.preventDefault();
  }, { passive: false });
  th.addEventListener('contextmenu', (e) => {
    if (press) e.preventDefault();
  });
}

// The mobile sticky "Filters" button and Stats table header sit below the site header, so they need
// the header's live height. Publish it as a CSS var; the header can wrap to two
// rows on a narrow phone, so it isn't a constant.
function syncHeaderHeight() {
  const h = document.querySelector('header');
  if (h) document.documentElement.style.setProperty('--header-h', `${h.offsetHeight}px`);
}
syncHeaderHeight();
if (typeof ResizeObserver !== 'undefined') new ResizeObserver(syncHeaderHeight).observe(document.querySelector('header'));

// The Stats page scrolls sideways, so the header and filter bar are pinned to this width
// (clientWidth excludes the vertical scrollbar, which 100vw does not).
function syncWindowWidth() {
  document.documentElement.style.setProperty('--window-w', `${document.documentElement.clientWidth}px`);
}
syncWindowWidth();
if (typeof ResizeObserver !== 'undefined') new ResizeObserver(syncWindowWidth).observe(document.documentElement);

window.addEventListener('resize', () => { sizePicks(); syncHeaderHeight(); syncWindowWidth(); });

// The teambuilder lives on our own Showdown server now, not an embed. We open
// the official Showdown client pointed at our server (the ~~host:port syntax),
// that's how you reach a custom server's rooms without hosting the client too.
// The teambuilder URL for the signed-in coach (self-hosted Showdown client with
// our league tiers baked in). buildTeambuilderUrl / openTeambuilderWith live in
// teambuilder.js so the "opened URL carries ?name" invariant is unit-tested.
function teambuilderUrl() {
  return buildTeambuilderUrl(Auth.user()?.username, null);
}

// The signed-in coach's season matchups as [{w: week, o: opponentName}], sorted
// by week, read from the already-loaded schedule (no fetch). Passed to the
// teambuilder so it can seed a folder of blank teams, one per matchup (see
// serve-client.js). Sync so openTeambuilder stays a single window.open that
// reliably carries ?name for auto-login.
function myMatchupsFromCache() {
  const d = currentSchedule;
  if (!d || !Array.isArray(d.matches) || d.myTeamId == null) return [];
  return d.matches
    .filter((m) => m.mine)
    .sort((a, b) => a.week - b.week)
    .map((m) => ({ w: m.week, l: m.round, o: m.homeTeamId === d.myTeamId ? m.awayName : m.homeName }));
}

// Ensure the schedule is cached, then return the matchups. Fired in the
// background (on boot and after a cold teambuilder open) so the next open seeds.
async function warmMatchups() {
  if (!currentSchedule && leagueId != null) {
    try {
      const res = await Auth.authFetch(`/api/leagues/${leagueId}/schedule`);
      if (res.ok) currentSchedule = await res.json();
    } catch { /* best-effort, seeding is optional */ }
  }
  return myMatchupsFromCache();
}

// Pre-built random teams (packed strings) from the coach's own roster, one per
// matchup, cached so a cold teambuilder open can seed a filled team per week.
// A single window.open on the click gesture can't await a fetch, so these are
// warmed in the background ahead of time (see boot + a cold open).
// Admin "build demo teams": [{player, team}] for every player, seeded as a folder
// per player onto the admin's own device on the next teambuilder open.
let demoTeamsCache = null;

// The signed-in coach's reroll roster key (see reroll.js), warmed on boot.
let rosterKeyCache = null;
async function warmRosterKey() {
  try {
    const res = await Auth.authFetch(`/api/leagues/${leagueId}/reroll`);
    if (res.ok) rosterKeyCache = (await res.json()).rosterKey ?? null;
  } catch { /* best-effort, the picker falls back to the applied roster */ }
}

// Reuse one named tab so repeated opens focus the same window instead of piling
// up duplicates. A SINGLE synchronous window.open in the click gesture keeps the
// popup unblocked and reliably carries ?name for auto-login.
function openTeambuilder() {
  const matchups = myMatchupsFromCache();
  // The "Week X vs <opponent>" folder is seeded with BLANK teams for the coach to
  // fill, we never pre-fill them. Only the admin's demo teams (when built) carry
  // content; those ride along in demoTeamsCache.
  openTeambuilderWith((...a) => window.open(...a), Auth.user()?.username, matchups, null, demoTeamsCache, rosterKeyCache, currentSchedule?.leagueName);
  if (!matchups.length) warmMatchups().catch(() => {});
}

// ── mobile nav drawer ────────────────────────────────────────────────────
// Open/close the slide-in tab drawer. The `.open`/`.nav-open` classes only do
// anything inside the mobile media query, so this is inert on desktop.
let navAnimTimer;
function setNav(open) {
  // The slide transition is enabled ONLY around a deliberate open/close (via the
  // temporary `nav-animate` class). So resizing the window across the mobile
  // breakpoint, which flips the drawer's transform from none to off-screen, can
  // never animate it, which is what made the menu flash open then retract.
  el.tabs.classList.add('nav-animate');
  clearTimeout(navAnimTimer);
  navAnimTimer = setTimeout(() => el.tabs.classList.remove('nav-animate'), 300);

  el.tabs.classList.toggle('open', open);
  el.navBackdrop.classList.toggle('open', open);
  document.body.classList.toggle('nav-open', open);
  el.navToggle.setAttribute('aria-expanded', open ? 'true' : 'false');
}
el.navToggle.onclick = () => setNav(!el.tabs.classList.contains('open'));
el.navBackdrop.onclick = () => setNav(false);

// Put the info tabs on their own row (and hide the divider) when the tabs can't
// share one. The class is removed before measuring so a toggled state never skews it.
function updateTabsSplit() {
  el.tabs.classList.remove('tabs--split');
  const tops = [...el.tabs.querySelectorAll('.tab')]
    .filter((t) => !t.hidden)
    .map((t) => t.offsetTop);
  if (tabsWrap(tops)) el.tabs.classList.add('tabs--split');
}
if (typeof ResizeObserver !== 'undefined') new ResizeObserver(updateTabsSplit).observe(el.tabs);
if (typeof MutationObserver !== 'undefined')
  new MutationObserver(updateTabsSplit).observe(el.tabs, { attributes: true, attributeFilter: ['hidden'], subtree: true });

document.querySelectorAll('.tab').forEach((t) => {
  t.onclick = () => {
    setNav(false); // picking a tab closes the mobile drawer
    // Teambuilder isn't an in-app view, it launches the external Showdown
    // builder in a new browser tab and leaves the user on their current view.
    if (t.dataset.view === 'teambuilder') { openTeambuilder(); return; }
    // My team isn't a view either, it opens the same team-page overlay you get
    // by clicking your own icon in the roster, for the signed-in user.
    if (t.dataset.view === 'teams') { openTeamsTab().then(() => recordNav()); return; }
    showView(t.dataset.view);
    recordNav();
  };
});

// ── scoreboard ─────────────────────────────────────────────────────────────
// Team standings + a few per-mon stat leaderboards, both ranked server-side from
// the stored battle stats (/api/leagues/{id}/scoreboard). Each list entry is
// tinted with the OPGB scheme (orange, purple, green, blue) from the top down,
// cycling every four rows.

let scoreboardData = null;

// A single four-colour gradient (Orange, Purple, Green, Blue) spread across the
// WHOLE standings list: the row at position i of n gets the colour interpolated
// at i/(n-1) along the four stops. Returned as an rgb() string for --opgb, which
// style.css turns into the row's left lip + wash.
const OPGB_STOPS = [[230, 126, 34], [139, 92, 246], [34, 197, 94], [59, 130, 246]];
function standingsColor(i, n) {
  const t = n <= 1 ? 0 : i / (n - 1);
  const seg = t * (OPGB_STOPS.length - 1);
  const idx = Math.min(OPGB_STOPS.length - 2, Math.floor(seg));
  const f = seg - idx;
  const a = OPGB_STOPS[idx], b = OPGB_STOPS[idx + 1];
  const c = a.map((v, k) => Math.round(v + (b[k] - v) * f));
  return `rgb(${c[0]}, ${c[1]}, ${c[2]})`;
}

async function ensureScoreboard() {
  const body = $('scoreboard-body');
  if (!body) return;
  if (scoreboardData) { renderScoreboard(); return; }
  const league = viewLeagueId();
  if (league == null) {
    body.replaceChildren(muted('No season yet, standings appear once a draft has started.'));
    return;
  }
  body.innerHTML = '<p class="muted">Loading…</p>';
  try {
    const res = await Auth.authFetch(`/api/leagues/${league}/scoreboard`);
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const data = await res.json();
    if (league !== viewLeagueId()) return; // a season change owns the tab
    scoreboardData = data;
    renderScoreboard();
  } catch (e) {
    body.replaceChildren(muted(`Couldn't load the standings, ${e.message}`));
  }
}

// The four leaderboards and how each mon's value is shown.
const LEADER_CATS = [
  { key: 'presence', label: 'Season presence', fmt: (v) => `${Math.round(v * 100)}%`,
    tip: "Field turns ÷ the team's total battle turns across the season, how much this mon was actually on the field." },
  { key: 'plusMinus', label: '+/−', fmt: (v) => (v > 0 ? `+${v}` : `${v}`),
    tip: 'KOs scored minus times fainted.' },
  { key: 'healing', label: 'Team Healing', fmt: (v) => `${Math.round(v)}%`,
    tip: 'HP restored to allies (Pollen Puff, Life Dew, ally Grassy Terrain). Excludes self-recovery like Rest/Recover.' },
  { key: 'damageRatio', label: 'Damage ratio', fmt: (v) => (v == null ? '–' : v.toFixed(2)),
    tip: 'Damage dealt vs taken, smoothed as (dealt+1)/(taken+1) so it never divides by zero.' },
];

function renderScoreboard() {
  const body = $('scoreboard-body');
  const data = scoreboardData;
  if (!body || !data) return;

  // The signed-in (or viewed-as) user's own team, so we can highlight their row +
  // their mons. The server resolves it from the caller's identity (null for an
  // admin with no team, or during impersonation the viewed-as coach's team).
  const myTeamId = data.myTeamId ?? null;

  const frag = document.createDocumentFragment();
  frag.appendChild(standingsCard(data.standings || [], myTeamId));

  const leadersWrap = document.createElement('div');
  leadersWrap.className = 'leaders-grid';
  for (const cat of LEADER_CATS) {
    leadersWrap.appendChild(leaderCard(cat, (data.leaders?.[cat.key]) || [], myTeamId));
  }
  frag.appendChild(leadersWrap);

  body.replaceChildren(frag);
}

function standingsCard(rows, myTeamId = null) {
  const card = document.createElement('section');
  card.className = 'card scoreboard-standings';
  card.appendChild(Object.assign(document.createElement('div'), { className: 'label', textContent: 'Standings' }));

  if (!rows.length) {
    card.appendChild(muted('No teams yet.'));
    return card;
  }

  const list = document.createElement('ol');
  list.className = 'standings-list';
  rows.forEach((r, i) => {
    const li = document.createElement('li');
    li.className = 'standings-row';
    li.style.setProperty('--opgb', standingsColor(i, rows.length));
    if (myTeamId != null && r.teamId === myTeamId) li.classList.add('standings-row--mine');

    const rank = document.createElement('span');
    rank.className = 'standings-rank';
    rank.textContent = `${i + 1}`;

    // The trainer's Discord avatar, just after their position. Synthetic coaches
    // (dummies / sim) and an avatar that fails to load get a blank slot so rows align.
    const avatar = avatarBubble(r.avatarUrl, 'standings-avatar');

    const name = document.createElement('span');
    name.className = 'standings-name';
    name.textContent = r.trainer;
    linkCoach(name, r.discordId, viewSeason);

    // The W–L record (which already conveys the win/loss differential the sort
    // leads on) plus the KO tiebreakers.
    const record = statChip('Record', recordText(r), 'Match record: wins-losses' + (r.draws ? '-draws' : ''));
    const koDiff = statChip('Diff', signed(r.koDiff), 'KO differential, counted per game: mons the opponents lost minus mons this team lost');
    const kos = statChip('KOs', `${r.totalKos}`, "Opposing mons this team's mons knocked out. Self-KOs are not credited, but still count toward Diff");
    const faints = statChip('Faints', `${r.totalFaints}`, "Total times the team's mons fainted");

    const stats = document.createElement('span');
    stats.className = 'standings-stats';
    stats.append(record, koDiff, kos, faints);

    li.append(rank, avatar, name, standingsMvp(r.mvp), stats);
    list.appendChild(li);
  });
  card.appendChild(list);
  return card;
}

// The team's MVP mon (best KO differential) as a compact labelled cell in the
// standings row. A dash for a team that hasn't played yet. Hidden on narrow
// windows (CSS) so it can't crowd the record chips.
function standingsMvp(mvp) {
  const cell = document.createElement('span');
  cell.className = 'standings-mvp';
  cell.append(Object.assign(document.createElement('span'), { className: 'standings-mvp-label', textContent: 'MVP' }));
  if (mvp) {
    // badge + sprite + tera share one line; wrapped so the stacked (mobile) layout
    // can put the label above and the name below them.
    const mon = document.createElement('span');
    mon.className = 'standings-mvp-mon';
    // Tier badge (S/A/B/C) before the sprite, so the name can stay plain white.
    mon.append(Object.assign(document.createElement('span'),
      { className: `tier-badge tier-badge--${mvp.tier}`, textContent: mvp.tier }));
    const img = document.createElement('img');
    img.className = 'standings-mvp-img';
    img.alt = ''; img.title = mvp.pokemon; img.loading = 'lazy';
    applySprite(img, mvp);
    mon.append(img);
    // Tera slot: always present (fixed width) so names line up whether or not the
    // MVP has a Tera type; the icon only fills it when there is one.
    const tera = document.createElement('span');
    tera.className = 'standings-mvp-tera';
    if (mvp.tera) tera.append(teraIcon(mvp.tera));
    mon.append(tera);
    cell.append(mon);
    cell.append(Object.assign(document.createElement('span'), { className: 'standings-mvp-name', textContent: mvp.pokemon }));
    cell.title = `Team MVP: ${mvp.pokemon} (${signed(mvp.kos - mvp.faints)} KO diff)`;
  } else {
    cell.append(Object.assign(document.createElement('span'), { className: 'standings-mvp-name muted', textContent: '–' }));
  }
  return cell;
}

function recordText(r) {
  return r.draws ? `${r.wins}–${r.losses}–${r.draws}` : `${r.wins}–${r.losses}`;
}

// ── power rankings ─────────────────────────────────────────────────────────

let powerData = null;

async function ensurePower() {
  const body = $('power-body');
  if (!body) return;
  if (powerData) { renderPower(); return; }
  body.replaceChildren(muted('Loading…'));
  try {
    const res = await Auth.authFetch('/api/power-rankings');
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    powerData = await res.json();
    renderPower();
  } catch (e) {
    body.replaceChildren(muted(`Couldn't load the power rankings, ${e.message}`));
  }
}

const rateText = (v) => (v == null ? '–' : v.toFixed(3).replace(/^0(?=\.)/, ''));
const moveText = (n) => (n > 0 ? `▲${n}` : n < 0 ? `▼${-n}` : '–');

function renderPower() {
  const body = $('power-body');
  const data = powerData;
  if (!body || !data) return;
  const rows = data.rankings || [];

  const card = document.createElement('section');
  card.className = 'card scoreboard-standings';
  card.appendChild(Object.assign(document.createElement('div'), { className: 'label', textContent: 'Power Rankings' }));
  if (!rows.length) {
    card.appendChild(muted('No games yet.'));
    body.replaceChildren(card);
    return;
  }

  const list = document.createElement('ol');
  list.className = 'standings-list';
  rows.forEach((r, i) => {
    const li = document.createElement('li');
    li.className = 'standings-row standings-row--power';
    li.style.setProperty('--opgb', standingsColor(i, rows.length));
    if (r.mine) li.classList.add('standings-row--mine');

    const rank = Object.assign(document.createElement('span'),
      { className: 'standings-rank', textContent: r.power == null ? '–' : `${i + 1}` });
    const name = Object.assign(document.createElement('span'), { className: 'standings-name', textContent: r.trainer });
    if (r.leagueId != null) linkCoach(name, r.coachId, seasonOfLeague(r.leagueId, currentLeagueId()));

    const stats = document.createElement('span');
    stats.className = 'standings-stats';
    stats.append(
      statChip('Power', rateText(r.power)),
      statChip('Record', recordText(r), 'All-time regular-season record: wins-losses' + (r.draws ? '-draws' : '')),
      statChip('SoS', rateText(r.oppWinPct), "Opponents' win rate, leaving out their games against this player"),
      statChip('Opp SoS', rateText(r.oppOppWinPct), "Opponents' strength of schedule"),
      statChip('Seasons', r.seasons, 'Seasons played'),
      statChip('Move', moveText(r.standingsRank == null ? 0 : r.standingsRank - (i + 1))));

    li.append(rank, avatarBubble(r.avatarUrl, 'standings-avatar'), name, stats);
    list.appendChild(li);
  });
  card.appendChild(list);
  body.replaceChildren(card);
}
const signed = (n) => (n > 0 ? `+${n}` : `${n}`);

function statChip(label, value, tip) {
  const chip = document.createElement('span');
  chip.className = 'stat-chip';
  if (tip) chip.title = tip; // hover explains what the column means
  const l = document.createElement('span'); l.className = 'stat-chip-label'; l.textContent = label;
  const v = document.createElement('span'); v.className = 'stat-chip-value'; v.textContent = value;
  chip.append(l, v);
  return chip;
}

// Every leaderboard shows this many ranks; ranks past the mons that actually
// contributed (the server only returns those) are filled with greyed-out slots.
const LEADER_SLOTS = 5;

function leaderCard(cat, entries, myTeamId = null) {
  const card = document.createElement('section');
  card.className = 'card leader-card';
  const title = Object.assign(document.createElement('div'), { className: 'label leader-title', textContent: cat.label });
  if (cat.tip) { title.title = cat.tip; title.tabIndex = 0; } // hover/focus explains the stat
  card.appendChild(title);

  const list = document.createElement('ol');
  list.className = 'leader-list';
  for (let i = 0; i < LEADER_SLOTS; i++) {
    const e = entries[i];
    // A mon that didn't contribute to this stat (value exactly 0) is shown as a
    // greyed empty slot, not a real row of "0". (The damage ratio is now smoothed
    // to a finite value that's never exactly 0, so it always shows a real row.)
    const contributed = e && e.value !== 0;
    list.appendChild(contributed ? leaderRow(cat, e, myTeamId) : emptyLeaderSlot());
  }
  card.appendChild(list);
  return card;
}

function leaderRow(cat, e, myTeamId = null) {
  const li = document.createElement('li');
  // The shared tier-entry standard: tier colour + a --mine boolean highlight for
  // a mon on the signed-in user's own team.
  const mine = myTeamId != null && e.teamId === myTeamId;
  li.className = `leader-row tier-entry${e.tier ? ` tier--${e.tier}` : ''}${mine ? ' tier-entry--mine' : ''}`;

  const img = document.createElement('img');
  img.className = 'leader-sprite'; img.alt = ''; img.loading = 'lazy';
  applySprite(img, e);

  const who = document.createElement('span');
  who.className = 'leader-who';
  const monLine = document.createElement('span');
  monLine.className = 'leader-mon-line';
  const mon = document.createElement('span'); mon.className = 'leader-mon'; mon.textContent = e.pokemon;
  monLine.append(mon);
  // C-tier mons drafted with a Tera type, show its type symbol beside the name.
  if (e.tera) monLine.append(teraIcon(e.tera));
  const trainer = document.createElement('span'); trainer.className = 'leader-trainer'; trainer.textContent = e.trainer;
  linkCoach(trainer, e.coachId, viewSeason);
  who.append(monLine, trainer);

  const val = document.createElement('span');
  val.className = 'leader-value';
  val.textContent = cat.fmt(e.value);

  li.append(img, who, val);
  return li;
}

// A placeholder rank for a category no (further) mon contributed to: a greyed,
// empty slot in place of showing a mon whose stat is zero.
function emptyLeaderSlot() {
  const li = document.createElement('li');
  li.className = 'leader-row leader-row--empty';
  const box = document.createElement('span'); box.className = 'leader-sprite leader-sprite--empty';
  const who = document.createElement('span'); who.className = 'leader-who';
  const mon = document.createElement('span'); mon.className = 'leader-mon'; mon.textContent = '–';
  who.append(mon);
  const val = document.createElement('span'); val.className = 'leader-value'; val.textContent = '–';
  li.append(box, who, val);
  return li;
}

// ── draft stats page ─────────────────────────────────────────────────────
// Analytics over the draft itself: which mons went instantly, which were passed
// over most, and how Tera types fared among picks vs rejections. Read-only view
// of /api/draft-stats, filtered by season.

let draftStatsData = null;
const draftStatsCache = new Map(); // season value → response
let draftStatsSeason = CURRENT_SEASON;
let draftStatsRequest = 0;
let draftStatsWired = false;
let draftSpeedSlowestFirst = false;

function resetDraftStats() {
  draftStatsData = null;
  draftStatsCache.clear();
}

async function ensureDraftStats() {
  const body = $('draftstats-body');
  if (!body) return;
  const request = ++draftStatsRequest;
  try {
    await ensureSeasons();
    const season = draftStatsSeason;
    if (!draftStatsCache.has(season)) {
      if (!body.querySelector('.dstat-card')) body.replaceChildren(muted('Loading…'));
      const res = await Auth.authFetch(draftStatsPath(season));
      if (!res.ok) throw new Error(`Failed (${res.status})`);
      draftStatsCache.set(season, await res.json());
    }
    if (request !== draftStatsRequest) return; // a newer season change owns the view
    draftStatsData = draftStatsCache.get(season);
    $('draftstats-filter-season').value = season;
    if (!draftStatsWired) {
      draftStatsWired = true;
      $('draftstats-filter-season').addEventListener('change', (e) => { draftStatsSeason = e.target.value; ensureDraftStats(); });
    }
    renderDraftStats();
  } catch (e) {
    if (request !== draftStatsRequest) return;
    body.replaceChildren(muted(`Couldn't load draft stats: ${e.message}`));
  }
}

function renderDraftStats() {
  const body = $('draftstats-body');
  const d = draftStatsData;
  if (!body || !d) return;
  if (!d.totalPicks) {
    body.replaceChildren(muted('No picks yet, analytics appear once the draft is under way.'));
    return;
  }

  // All six tables sit in one horizontal row; the row scrolls sideways when the
  // cards run past the viewport (see .dstat-grid). Tera titles are prefixed so the
  // two "Most rejected" cards don't read the same when they're side by side.
  const undraftables = d.pokemon.undraftables || [];
  const undraftablesCard = monListCard('Undraftables', undraftables,
    `These ${undraftables.length} Pokémon decided they weren't gonna.`,
    { count: false, drafter: false });

  const grid = document.createElement('div');
  grid.className = 'dstat-grid';
  grid.append(
    monListCard('Instant picks', d.pokemon.instantPicks,
      'Drafted the moment they were offered, never once passed over.',
      draftStatsSeason === ALL_SEASONS
        ? { value: (r) => r.times, valueTitle: (n) => `Instant pick in ${n} season${n === 1 ? '' : 's'}` }
        : { count: false }),
    monListCard('Most rejected', d.pokemon.mostRejected,
      'How many times each mon was offered but passed over.'),
    monListCard('Put Me In Coach!!!', d.pokemon.putMeInCoach,
      'The most-rejected mons that still made it onto a team.'),
    undraftablesCard,
    teraCountCard('Tera Most Picked', d.tera.mostPicked, 'Most common Tera type among chosen picks.'),
    teraCountCard('Tera Most Rejected', d.tera.mostRejected, 'Most common Tera type among passed-over options.'),
    teraRateCard('Tera Pick Rate', d.tera.pickRate),
    drafterSpeedCard(d.drafters),
  );

  body.replaceChildren(grid);
}

function dstatCard(title, hint) {
  const card = document.createElement('section');
  card.className = 'card dstat-card';
  card.append(Object.assign(document.createElement('div'), { className: 'label', textContent: title }));
  if (hint) card.append(Object.assign(document.createElement('p'), { className: 'dstat-hint muted', textContent: hint }));
  return card;
}

function monListCard(title, rows, hint, opts = {}) {
  const card = dstatCard(title, hint);
  if (!rows || !rows.length) { card.append(muted('None yet.')); return card; }
  const ol = document.createElement('ol');
  ol.className = 'dstat-list';
  const valueOf = opts.value || ((r) => r.rejections);
  const valueTitle = opts.valueTitle || ((n) => `Passed over ${n} time${n === 1 ? '' : 's'}`);
  for (const r of rows) {
    const li = document.createElement('li');
    // Highlight mons on the logged-in coach's own team.
    li.className = `dstat-row tier-entry${r.tier ? ` tier--${r.tier}` : ''}${r.mine ? ' tier-entry--mine' : ''}`;
    li.append(monImg(r));

    // Name up top, with a small line under it naming who drafted it (or Undrafted).
    // The drafter line is suppressed where every row is undrafted (e.g. Undraftables).
    const who = document.createElement('span');
    who.className = 'dstat-who';
    const name = document.createElement('span');
    name.className = 'dstat-name';
    name.textContent = r.name;
    who.append(name);
    if (opts.drafter !== false) {
      const by = document.createElement('span');
      by.className = 'dstat-drafter' + (r.trainer ? '' : ' dstat-drafter--none');
      by.textContent = r.trainer || 'Undrafted';
      if (r.trainer) linkCoach(by, r.coachId, rowSeason(draftStatsSeason, r.leagueId, currentLeagueId()));
      who.append(by);
    }
    li.append(who);

    const n = opts.count === false ? null : valueOf(r);
    if (n != null) {
      const val = document.createElement('span');
      val.className = 'dstat-value';
      val.textContent = `×${n}`;
      val.title = valueTitle(n);
      li.append(val);
    }
    ol.append(li);
  }
  card.append(ol);
  return card;
}

// Every coach ranked by their median time on the clock; the toggle flips the order.
function drafterSpeedCard(drafters) {
  const card = dstatCard('Drafters', 'Median time on the clock per turn, timed-out turns included.');
  card.classList.add('dstat-speed-card');
  if (!drafters || !drafters.length) { card.append(muted('No pick times recorded.')); return card; }

  const seg = document.createElement('div');
  seg.className = 'dstat-order';
  const ol = document.createElement('ol');
  ol.className = 'dstat-list';
  const buttons = [['Fastest', false], ['Slowest', true]].map(([label, slowest]) => {
    const b = Object.assign(document.createElement('button'), { type: 'button', textContent: label });
    b.onclick = () => { draftSpeedSlowestFirst = slowest; fill(); };
    return [b, slowest];
  });
  seg.append(...buttons.map(([b]) => b));

  const fill = () => {
    for (const [b, slowest] of buttons) b.setAttribute('aria-pressed', String(slowest === draftSpeedSlowestFirst));
    ol.replaceChildren(...drafterOrder(drafters, draftSpeedSlowestFirst).map(drafterSpeedRow));
  };
  fill();
  card.append(seg, ol);
  return card;
}

function drafterSpeedRow(r) {
  const li = document.createElement('li');
  li.className = `dstat-row tier-entry dstat-speed-row${r.mine ? ' tier-entry--mine' : ''}`;
  const rank = Object.assign(document.createElement('span'), { className: 'dstat-rank', textContent: r.rank });
  const who = document.createElement('span');
  who.className = 'dstat-who';
  const drafter = Object.assign(document.createElement('span'), { className: 'dstat-name', textContent: r.name });
  linkCoach(drafter, r.coachId, rowSeason(draftStatsSeason, r.leagueId, currentLeagueId()));
  who.append(
    drafter,
    Object.assign(document.createElement('span'), { className: 'dstat-drafter', textContent: `${r.turns} turn${r.turns === 1 ? '' : 's'}` }),
  );
  const val = Object.assign(document.createElement('span'), { className: 'dstat-value', textContent: turnDuration(r.medianSeconds) });
  li.append(rank, avatarBubble(r.avatarUrl, 'standings-avatar'), who, val);
  return li;
}

function teraCountCard(title, rows, hint) {
  const card = dstatCard(title, hint);
  if (!rows || !rows.length) { card.append(muted('No Tera data yet.')); return card; }
  const max = Math.max(...rows.map((r) => r.count), 1);
  const ol = document.createElement('ol');
  ol.className = 'dstat-list';
  for (const r of rows) ol.append(teraBarRow(r.type, `${r.count}`, r.count / max));
  card.append(ol);
  return card;
}

function teraRateCard(title, rows) {
  const card = dstatCard(title, 'Of every time a Tera type was offered, the share that was picked.');
  card.classList.add('dstat-rate-card'); // keeps the original gradient direction
  if (!rows || !rows.length) { card.append(muted('No Tera data yet.')); return card; }
  // Bars are relative to the top rate in the list, not out of a flat 100%.
  const max = Math.max(...rows.map((r) => r.rate), 0.0001);
  const ol = document.createElement('ol');
  ol.className = 'dstat-list';
  for (const r of rows) {
    const row = teraBarRow(r.type, `${(r.rate * 100).toFixed(1)}%`, r.rate / max);
    row.title = `${r.picked} picked of ${r.picked + r.rejected} offered`;
    ol.append(row);
  }
  card.append(ol);
  return card;
}

function teraBarRow(type, valueText, frac) {
  const li = document.createElement('li');
  li.className = `dstat-row dstat-tera-row type--${type.toLowerCase()}`;
  // The Tera type symbol labels the row.
  li.append(teraIcon(type));
  const name = document.createElement('span');
  name.className = 'dstat-name dstat-tera-name';
  name.textContent = type;
  const bar = document.createElement('span');
  bar.className = 'dstat-bar';
  const fill = document.createElement('span');
  fill.className = 'dstat-bar-fill';
  fill.style.width = `${Math.max(4, Math.round((frac || 0) * 100))}%`;
  bar.append(fill);
  const val = document.createElement('span');
  val.className = 'dstat-value';
  val.textContent = valueText;
  li.append(name, bar, val);
  return li;
}

// ── boot ───────────────────────────────────────────────────────────────

setInterval(renderTimer, 1000); // tick locally; the server is authoritative

// Wire handlers defensively: one missing element (e.g. a cached HTML/JS
// mismatch) must not throw and leave every other button dead.
const on = (id, handler) => { const node = $(id); if (node) node.onclick = handler; };

on('play', async () => {
  // No separate save: the pre-start settings are read straight off their inputs
  // and handed to start, so the numbers the admin sees are the ones used. Only
  // sent while the settings panel is up (i.e. NotStarted), a Paused resume keeps
  // whatever was already configured.
  let body;
  if (!el.draftSettings.hidden) {
    const weeks = parseInt(el.setWeeks.value, 10);
    const hours = parseFloat(el.setTimeout.value);
    if (Number.isFinite(weeks) && Number.isFinite(hours)) {
      body = { weeks, pickTimerSeconds: Math.round(hours * 3600) };
    }
  }
  showDraftError(await postDraft(`/api/admin/drafts/${draftId}/start`, body) ?? '');
  await refreshDraft();
});

on('rollback', async () => {
  if (!confirm('Undo the most recent pick?')) return;
  // Owner-or-admin route: a coach can undo their own last pick.
  showDraftError(await postDraft(`/api/drafts/${draftId}/rollback`) ?? '');
  await refreshDraft();
});

on('abort', async () => {
  if (!confirm('Abort the draft? Every pick is undone and the pool is restored.')) return;
  showDraftError(await postDraft(`/api/admin/drafts/${draftId}/abort`) ?? '');
  await refreshDraft();
});

// Admin: re-pull the pool from the source Google Sheet, in any draft state.
// Touches only the Pokémon pool; readied players, teams, picks, the clock and the
// draft state are left alone, and drafted / currently-offered mons are never
// removed, so this is safe in the lobby, mid-draft and after the draft.
on('sync-pokedex', async () => {
  const btn = el.syncPokedex;
  if (!btn) return;
  const say = (msg) => {
    if (!el.syncPokedexMsg) return;
    el.syncPokedexMsg.textContent = msg;
    el.syncPokedexMsg.hidden = !msg;
  };
  btn.disabled = true;
  const label = btn.textContent;
  btn.textContent = '⟳ Refreshing…';
  say('');
  try {
    const res = await Auth.authFetch(`/api/admin/drafts/${draftId}/sync-pokedex`, { method: 'POST' });
    const body = await res.json().catch(() => null);
    if (!res.ok) throw new Error(body?.error ?? `Failed (${res.status})`);
    poolBySeason.delete(CURRENT_SEASON); // the tier list re-fetches the new pool the next time it opens
    const tierlist = $('view-tierlist');
    if (tierlist && !tierlist.hidden) await ensureTierList();
    say(`Pokédex refreshed: ${body.changed} row(s) changed, ${body.total} in the pool.`);
  } catch (e) {
    say(`Could not refresh the Pokédex, ${e.message}`);
  } finally {
    btn.disabled = false;
    btn.textContent = label;
  }
});

// Dev-only: replace the league with the canned, fully-played ZST 3 test season.
on('sim-season', async () => {
  if (!confirm('Load ZST 3, replace this league with the canned test season (real teams, drafted rosters, played matches)? This wipes the current draft.')) return;
  el.simSeason.disabled = true;
  const label = el.simSeason.textContent;
  el.simSeason.textContent = 'Loading… (fetching replays)';
  try {
    const res = await Auth.authFetch('/dev/simulate-season', { method: 'POST' });
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const r = await res.json();
    resetStats(); // fresh season → drop cached stats
    resetDraftStats(); // and the draft-analytics cache
    await refreshDraft();
    loadPlayers();
    showDraftError(`Simulated season: ${r.teams} teams, ${r.picks} picks, ${r.matches} matches.`);
  } catch (e) {
    showDraftError(`Sim failed, ${e.message}`);
  } finally {
    el.simSeason.disabled = false;
    el.simSeason.textContent = label;
  }
});

// Purely-random season: synthetic teams, a random valid draft, random stats. No
// replays, so it returns instantly. Same wipe warning as the real one.
// Replace the league with a random test season. teams=null uses the endpoint's
// default; pass a number (e.g. 16) to force that many synthetic players, the
// server clamps it to what the pool can fill. btn is the button that triggered it,
// so its own label reflects progress.
async function runRandomSim(teams, btn) {
  const battles = el.simBattles.checked;
  const how = battles
    ? 'real headless Showdown battles (results + stats recorded from the logs)'
    : 'no battles (the schedule stays pending)';
  const who = teams ? `${teams} synthetic players` : 'synthetic teams';
  if (!confirm(`Replace this league with a RANDOM test season, ${who}, random draft, and ${how}? This wipes the current draft.`)) return;
  btn.disabled = true;
  const label = btn.textContent;
  btn.textContent = battles ? 'Simulating battles…' : 'Simulating…';
  try {
    const q = new URLSearchParams({ real: battles });
    if (teams) q.set('teams', teams);
    const res = await Auth.authFetch(`/dev/simulate-random-season?${q}`, { method: 'POST' });
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const r = await res.json();
    resetStats(); // fresh season → drop cached stats
    resetDraftStats(); // and the draft-analytics cache
    await refreshDraft();
    loadPlayers();
    let msg = `Random season: ${r.teams} teams, ${r.picks} picks, ${r.skips ? `${r.skips} skips, ` : ''}${r.matches} matches (${r.realBattles ? 'real battles, results + stats recorded from the logs' : 'no battles, schedule left pending'}).`;

    // Build demo teams: an example team for every player, cached to seed onto THIS
    // (the admin's) device as a folder per player the next time the Teambuilder opens.
    if (el.demoTeams.checked) {
      btn.textContent = 'Building demo teams…';
      const n = await prepareDemoTeams();
      if (n != null) msg += ` Demo teams for ${n} players ready, open Teambuilder to see them.`;
    }
    showDraftError(msg);
  } catch (e) {
    showDraftError(`Sim failed, ${e.message}`);
  } finally {
    btn.disabled = false;
    btn.textContent = label;
  }
}

on('sim-random-season', () => runRandomSim(null, el.simRandomSeason));
on('sim-random-16', () => runRandomSim(16, el.simRandom16));

// Download a JSON snapshot of the season so far: every draft pick, every stored
// replay, and the captured team builds. Admin-only (the endpoint enforces it).
on('snapshot-season', async () => {
  if (leagueId == null) return;
  const label = prompt('Snapshot label (optional)', '');
  if (label == null) return;
  el.snapshotSeason.disabled = true;
  try {
    const res = await Auth.authFetch(`/api/leagues/${leagueId}/snapshot?label=${encodeURIComponent(label)}`);
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const data = await res.json();
    const blob = new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = data.fileName;
    document.body.append(a); a.click(); a.remove();
    URL.revokeObjectURL(url);
    const withPaste = data.matches.filter((mt) => mt.homeTeamExport || mt.awayTeamExport).length;
    showDraftError(`Snapshot saved: ${data.picks.length} picks, ${data.matches.length} matches (${withPaste} with team builds).`);
  } catch (e) {
    showDraftError(`Snapshot failed: ${e.message}`);
  } finally {
    el.snapshotSeason.disabled = false;
  }
});

// Start the next season: a new league with this one's rules and pool, which the
// whole site then follows. Admin-only (the endpoint enforces it).
on('new-season', async () => {
  const name = prompt('New season name', '');
  if (!name?.trim()) return;
  el.newSeason.disabled = true;
  try {
    const res = await Auth.authFetch('/api/admin/seasons', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name }),
    });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error || `Failed (${res.status})`);
    reloadOnNewestSeason();
  } catch (e) {
    showDraftError(`New season failed: ${e.message}`);
    el.newSeason.disabled = false;
  }
});

// After a season is added or deleted the site starts again on the newest one.
function reloadOnNewestSeason() {
  history.replaceState(null, '', navUrl({ ...currentNav(), season: null }, location.href));
  location.reload();
}

on('delete-season', async () => {
  const target = draftForSeason(seasonDrafts, viewSeason);
  if (!target) return;
  const typed = prompt(`Type "${target.league}" to delete it`, '');
  if (typed?.trim() !== target.league) return;
  el.deleteSeason.disabled = true;
  try {
    const res = await Auth.authFetch(
      `/api/admin/seasons/${target.leagueId}?confirm=${encodeURIComponent(target.league)}`,
      { method: 'DELETE' },
    );
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error || `Failed (${res.status})`);
    reloadOnNewestSeason();
  } catch (e) {
    showDraftError(`Delete season failed: ${e.message}`);
    el.deleteSeason.disabled = false;
  }
});

// Restore a whole season from a snapshot JSON file: pick a file, POST it, and the
// server wipes + rebuilds the league (teams, picks, schedule, results). Admin-only.
async function restoreFromFile(file) {
  if (!file || leagueId == null) return;
  if (!confirm(`Restore this league from "${file.name}"? This WIPES the current draft, schedule and results, then rebuilds them from the snapshot.`)) return;
  el.restoreSeason.disabled = true;
  const label = el.restoreSeason.textContent;
  el.restoreSeason.textContent = 'Restoring…';
  try {
    const body = await file.text();
    const res = await Auth.authFetch(`/api/leagues/${leagueId}/snapshot`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body,
    });
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    const r = await res.json();
    resetStats(); resetDraftStats(); scoreboardData = null; powerData = null; scheduleData = null; currentSchedule = null;
    await refreshDraft();
    loadPlayers();
    showDraftError(`Restored: ${r.teams} teams, ${r.picks} picks${r.missedPicks ? ` (${r.missedPicks} unmatched)` : ''}, ${r.matches} matches (${r.recorded} results recorded).`);
  } catch (e) {
    showDraftError(`Restore failed: ${e.message}`);
  } finally {
    el.restoreSeason.disabled = false;
    el.restoreSeason.textContent = label;
  }
}

on('restore-season', async () => {
  // Prefer the File System Access picker: it can start at the Desktop (where the
  // daily-snapshot folder lives) and remembers the last folder used per id, so it
  // reopens straight into the snapshots folder next time. Falls back to a classic
  // file input where the API isn't available.
  if (window.showOpenFilePicker) {
    try {
      const [handle] = await window.showOpenFilePicker({
        id: 'draft-snapshots',
        startIn: 'desktop',
        multiple: false,
        types: [{ description: 'Season snapshot', accept: { 'application/json': ['.json'] } }],
      });
      await restoreFromFile(await handle.getFile());
    } catch (e) {
      if (e?.name !== 'AbortError') showDraftError(`Restore failed: ${e.message}`);
    }
    return;
  }
  el.restoreFile.click();
});
el.restoreFile?.addEventListener('change', async () => {
  const file = el.restoreFile.files?.[0];
  el.restoreFile.value = ''; // let the same file be picked again later
  await restoreFromFile(file);
});

// Fetch one demo team per readied-up participant (roster if drafted, else a random
// team from the pool) and cache it to seed onto the admin's device on the next
// Teambuilder open. Returns the player count, or null on failure. Best-effort.
async function prepareDemoTeams() {
  try {
    const dres = await Auth.authFetch('/api/teams/demo');
    if (!dres.ok) return null;
    demoTeamsCache = ((await dres.json()).teams || []).filter((t) => t.team);
    return demoTeamsCache.length;
  } catch { return null; }
}

// Checking "Build demo teams" prepares them immediately, no sim required, so a
// real league with readied-up players can seed example teams. Unchecking clears.
el.demoTeams?.addEventListener('change', async () => {
  if (!el.demoTeams.checked) { demoTeamsCache = null; return; }
  const label = el.demoTeamsLabel;
  if (label) label.style.opacity = '0.6';
  const n = await prepareDemoTeams();
  if (label) label.style.opacity = '';
  if (n != null) showDraftError(`Demo teams for ${n} players ready, open Teambuilder to see them.`);
  else { el.demoTeams.checked = false; showDraftError('Could not build demo teams (no readied players yet?).'); }
});

// Ready up / leave before the draft starts. The broadcast updates other clients;
// we refresh locally so the button and roster flip immediately.
on('ready', async () => {
  const action = draft?.myReady ? 'leave' : 'ready';
  showDraftError(await postDraft(`/api/drafts/${draftId}/${action}`) ?? '');
  await refreshDraft();
  loadPlayers();
});

// Admin: add a synthetic coach to fill the roster (readied into a not-yet-started
// draft, so it joins like any coach who signed up).
on('add-dummy', async () => {
  if (el.addDummy) el.addDummy.disabled = true;
  try {
    const res = await Auth.authFetch('/api/admin/dummies', { method: 'POST' });
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    await refreshDraft();
    loadPlayers();
    renderImpersonation(Auth.user()); // the new dummy joins the "View as" list
  } catch (e) {
    showDraftError(`Could not add dummy, ${e.message}`);
  } finally {
    if (el.addDummy) el.addDummy.disabled = false;
  }
});

// Admin: ready every existing dummy into the not-yet-started draft at once, so a
// test roster fills without clicking each one.
on('ready-all-dummies', async () => {
  if (el.readyAllDummies) el.readyAllDummies.disabled = true;
  try {
    const res = await Auth.authFetch('/api/admin/dummies/ready-all', { method: 'POST' });
    if (!res.ok) throw new Error(`Failed (${res.status})`);
    await refreshDraft();
    loadPlayers();
  } catch (e) {
    showDraftError(`Could not ready dummies: ${e.message}`);
  } finally {
    if (el.readyAllDummies) el.readyAllDummies.disabled = false;
  }
});

// The team page has no Back button: leave it by clicking any other nav tab (which
// closes it via showView) or pressing Escape.
window.addEventListener('keydown', (e) => {
  if (e.key !== 'Escape') return;
  if (el.tabs.classList.contains('open')) { setNav(false); return; }
  if (!el.teamPage || el.teamPage.hidden) return;
  closeTeam();
  recordNav();
});

on('login', async () => {
  try { await Auth.login(); }
  catch (e) { el.signinError.textContent = e.message; el.signinError.hidden = false; }
});

// From the sign-in card back to browsing. The counterpart of the header's Sign in.
on('browse-visitor', async () => {
  try { await Auth.visitorSignIn(); await signedIn(); }
  catch (e) { el.signinError.textContent = e.message; el.signinError.hidden = false; }
});

// A visitor asking for a real account. Drops the pass first: staying "signed in"
// as a visitor while the Discord round trip runs would leave a stale session
// behind if the login is abandoned. Any invite they arrived on is kept, they may
// well have browsed before deciding to claim it.
on('signin-player', () => {
  Auth.dropVisitor();
  signedOut();
});

// Admin: copy a player invite link. Whoever opens it can sign in with Discord and
// join as a coach; without one, a new Discord account is turned away and can only
// browse. The link is single-purpose and expires, see TokenService.IssueInvite.
on('copy-invite', async () => {
  const btn = el.copyInvite;
  if (!btn) return;
  const say = (msg) => {
    if (!el.copyInviteMsg) return;
    el.copyInviteMsg.textContent = msg;
    el.copyInviteMsg.hidden = !msg;
  };
  btn.disabled = true;
  say('');
  try {
    const res = await Auth.authFetch('/api/admin/invite', { method: 'POST' });
    const body = await res.json().catch(() => null);
    if (!res.ok) throw new Error(body?.error ?? `Failed (${res.status})`);
    const copied = await copyText(body.url);
    say(copied
      ? `Player invite copied, good for ${body.days} day${body.days === 1 ? '' : 's'}.`
      : body.url);
  } catch (e) {
    say(`Could not create an invite, ${e.message}`);
  } finally {
    btn.disabled = false;
  }
});

// Clipboard write with a fallback: navigator.clipboard needs a secure context,
// and the dev site is reachable over plain http on the LAN.
async function copyText(text) {
  try { await navigator.clipboard.writeText(text); return true; }
  catch { /* fall through */ }
  try {
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    const ok = document.execCommand('copy');
    ta.remove();
    return ok;
  } catch { return false; }
}

// Dev-only "Sign in as" picker (localhost). Lists existing accounts (admin + every
// coach) so you can drive the app without Discord. Hidden and inert in production
// (the /dev/* routes 404 there, so populate just fails quietly).
const isLocalhost = location.hostname === 'localhost' || location.hostname === '127.0.0.1';
async function loadDevSignin() {
  if (!isLocalhost || !el.devSignin || !el.devSigninSelect) return;
  let accounts;
  try { accounts = await Auth.devAccounts(); }
  catch { return; } // not in Development, leave it hidden
  el.devSigninSelect.replaceChildren(
    new Option('Choose an account…', ''),
    ...accounts.map((a) => {
      const o = new Option(a.username + (a.isAdmin ? ' (admin)' : ''), a.discordId);
      o.dataset.admin = a.isAdmin ? '1' : '';
      return o;
    }),
  );
  el.devSignin.hidden = false;
}
if (el.devSigninSelect) el.devSigninSelect.onchange = async (e) => {
  const opt = e.target.selectedOptions[0];
  const id = e.target.value;
  if (!id) return;
  try { await Auth.devSignInAs(id, opt?.dataset.admin === '1'); await signedIn(); }
  catch (err) { el.signinError.textContent = err.message; el.signinError.hidden = false; e.target.value = ''; }
};

on('logout', async () => {
  await Auth.logout();
  signedOut();
});

// Admin: pick a dummy coach to view as, or pop back to your own account. Guarded
// like the on() handlers, a missing #view-as (cached HTML/JS mismatch) must not
// throw here at module load, which would stop boot() and kill the whole app.
if (el.viewAs) el.viewAs.onchange = async (e) => {
  const id = e.target.value;
  if (!id) return;
  try { await Auth.impersonate(id); location.reload(); }
  catch (err) { alert(err.message); e.target.value = ''; }
};
on('stop-view-as', () => { Auth.stopImpersonating(); location.reload(); });

// A hard reload (Ctrl+F5, Ctrl/Cmd+Shift+R) used to wipe the session here, on the
// theory that it means "start clean". It doesn't: people hard-reload to get fresh
// assets, and it cost them a full Discord re-auth every time. Cache-busting is the
// `?v=` on each asset in index.html; signing out is the Sign out button.

// zst.loomhozer.ca#ZST 4 Archive shows that season's frozen site in place of this one,
// and changing the fragment swaps between them.
function showArchive(archive) {
  document.title = `${archive.name}: hoZer's Showdown Throwdown`;
  const frame = document.createElement('iframe');
  frame.className = 'archive-frame';
  frame.title = archive.name;
  frame.src = archive.url;
  document.body.replaceChildren(frame);
}

function watchArchiveFragment(shown) {
  window.addEventListener('hashchange', () => {
    const wanted = archiveFor(location.hash, window.DRAFT_CONFIG.archives);
    if (wanted?.url !== shown?.url) location.reload();
  });
}

(async function boot() {
  const archive = archiveFor(location.hash, window.DRAFT_CONFIG.archives);
  watchArchiveFragment(archive);
  if (archive) { showArchive(archive); return; }

  // Before anything reads the URL: an admin's ?invite=… is stashed and stripped
  // so it survives the round trip through Discord.
  const invited = !!Auth.captureInvite();

  // DraftBot's dashboard docks this page and opens it as a coach with ?as=<id>.
  // Only Development serves /dev/token, so elsewhere this just shows the error.
  const signInAs = new URL(location.href).searchParams.get('as');
  let openAsTeam = false;
  if (signInAs) {
    const url = new URL(location.href);
    url.searchParams.delete('as');
    history.replaceState({}, '', url.pathname + url.search + url.hash);
    try { await Auth.devSignInAs(signInAs); openAsTeam = true; }
    catch (e) {
      el.signinError.textContent = e.message;
      el.signinError.hidden = false;
    }
  }

  let loginFailed = false;
  try {
    await Auth.handleRedirect();
  } catch (e) {
    el.signinError.textContent = e.message;
    el.signinError.hidden = false;
    loginFailed = true;
  }

  if (Auth.isLoggedIn()) {
    await signedIn();
    if (openAsTeam) {
      openTeam(signInAs);
      recordNav({ replace: true });
    }
    return;
  }

  // Arriving with an invite means someone was sent here to become a player, so
  // they get the sign-in card. So does a login that just failed, with its reason
  // still on screen. Everyone else browses: the league is public, and the default
  // entry is a visitor pass, no Discord prompt.
  if (invited || loginFailed) { signedOut(); return; }

  try { await Auth.visitorSignIn(); await signedIn(); }
  catch (e) {
    // No pass, no reads. Fall back to the sign-in card rather than a blank page.
    el.signinError.textContent = e.message;
    el.signinError.hidden = false;
    signedOut();
  }
})();
