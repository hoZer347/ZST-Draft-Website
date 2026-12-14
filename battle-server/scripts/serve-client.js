'use strict';

// Static file server for our self-hosted Showdown client
// (battle-server/client/play.pokemonshowdown.com), exposed at play.loomhozer.ca
// through the Cloudflare tunnel. We serve the whole client: scripts, stylesheets and
// dex data alike (see lib/client-shell.js for why hotlinking upstream broke every
// battle, then the team buttons). Serving the stylesheets pulls their relative
// url(../fx/...) backgrounds local with them. The megas newer than the pinned client
// and the pokemon icon sheet are served from here too (scripts/patch-client-sprites.js).
// What stays remote: every other sprite, the audio and the set files. The shell points
// Dex.resourcePrefix at the CDN (SHOWDOWN_CDN) and Dex.fxPrefix at our fx/; client code
// that builds those URLs from Config.routes.client (our host) is made origin-relative,
// and a missing /sprites/, /audio/ or /data/sets/ file redirects to the CDN. Also
// remote: data/pokedex-mini.js, which our checkout does not carry, and clean-cookies.php,
// which only the CDN can run as PHP.
//
// gzips compressible responses (the tier data is ~15 MB raw, ~1.7 MB gzipped)
// and caches the compressed bytes in memory, so it stays fast over a home
// connection without a CDN.
//
//   PORT=8791 node scripts/serve-client.js

const http = require('http');
const fs = require('fs');
const path = require('path');
const zlib = require('zlib');
const {
  rewriteCdnAssets,
  originRelativeAssets,
  storageOriginFollowsProtocol,
  injectDexPrefixes,
  cdnFallbackUrl,
  SHOWDOWN_CDN,
  CDN_REDIRECT_CACHE,
} = require('../lib/client-shell');
const { BANS_FILE, startTierSync } = require('../lib/tier-sync');
const { patchMainMenu } = require('../lib/client-format-default');
const { ORIGIN_TOOLTIP } = require('../lib/client-origin-tooltip');
const { requiredMovesFrom } = require('../lib/roster-teambuilder');
const { moveAliasesFrom, expandBans, leagueBansScript } = require('../lib/client-league-bans');

const ROOT = path.join(__dirname, '..', 'client', 'play.pokemonshowdown.com');
const MAINMENU_FILE = path.join(ROOT, 'js', 'oldclient', 'client-mainmenu.js');
const STORAGE_FILE = path.join(ROOT, 'js', 'oldclient', 'storage.js');
const ORIGIN_ASSET_FILES = new Set([
  path.join(ROOT, 'js', 'battle-animations-moves.js'),
  path.join(ROOT, 'js', 'battle-sound.js'),
  path.join(ROOT, 'js', 'oldclient', 'client-teambuilder.js'),
]);
const PORT = Number(process.env.PORT || 8791);
// The Showdown server the client connects to on localhost. Unset keeps config.js's
// default (:8787); an isolated test stack sets its own so it never touches live.
const BATTLE_PORT = Number(process.env.BATTLE_PORT || 0);
// The .NET API, for the same-origin roster proxy below (avoids the teambuilder
// having to reach the API cross-origin). Same host the report plugin posts to.
const API_BASE = (process.env.DRAFT_REPORT_URL || 'http://localhost:5211/api/showdown/report')
  .replace(/\/api\/showdown\/report\/?$/, '');

const MIME = {
  '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8', '.json': 'application/json; charset=utf-8',
  '.png': 'image/png', '.gif': 'image/gif', '.jpg': 'image/jpeg', '.svg': 'image/svg+xml',
  '.ico': 'image/x-icon', '.woff': 'font/woff', '.woff2': 'font/woff2', '.map': 'application/json',
  '.ttf': 'font/ttf', '.eot': 'application/vnd.ms-fontobject',
  '.wav': 'audio/wav', '.mp3': 'audio/mpeg', '.txt': 'text/plain; charset=utf-8',
};
const COMPRESSIBLE = new Set(['.html', '.js', '.css', '.json', '.svg', '.map', '.txt']);
const VERSIONED_SPRITE = /^\/sprites\/[^?]+\?v=[0-9a-f]+$/;
const IMMUTABLE = 'public, max-age=31536000, immutable';

// Auto-login the coach into the self-hosted Showdown client when the draft app's
// Teambuilder tab opens it with ?name=<coach>. Our server runs noguestsecurity,
// so a chosen name needs no login-server assertion, we send `/trn <name>,0,`.
// Kept in our launcher, not the vendored client, so it survives a client rebuild.
//
// Two parts, because timing matters:
//  - CAPTURE_HEAD runs FIRST (injected right after <head>), before any client
//    script. The classic client strips the query string during init
//    (history.replaceState in dispatchFragment); on our same-origin dev host that
//    init now runs immediately, so a bottom-of-page read would find ?name already
//    gone. Capturing it up top, into window + storage, beats that race. It also
//    CACHES the name in localStorage and falls back to it, so a coach who never
//    came through the draft app (a bookmark, a battle link, a reopened browser) is
//    still signed in as themselves instead of an anonymous Guest who can't chat.
//  - AUTOLOGIN runs LAST (appended after the client scripts, once `app` exists)
//    and keeps the login up for the life of the page. Both live in lib/auto-login.js.
// The team-seeding logic lives in lib/seed-teams.js (pure + unit-tested). We inline
// its SOURCE into the page so the browser and the Node tests run the identical code
//, the file attaches `seedTeams` to window. A second script then reads the URL +
// localStorage, calls it, and writes the result back.
const SEED_LIB = fs.readFileSync(path.join(__dirname, '..', 'lib', 'seed-teams.js'), 'utf8');
// Inlined into the page so the browser and the Node tests share the exact roster ->
// buildable-species mapping (see ROSTER_RESTRICT below and test/roster-teambuilder.test.js).
const ROSTER_LIB = fs.readFileSync(path.join(__dirname, '..', 'lib', 'roster-teambuilder.js'), 'utf8');
const LEAGUE_BANS_FILE = process.env.LEAGUE_BANS_FILE || BANS_FILE;
const MOVE_ALIASES = moveAliasesFrom(require(path.join(ROOT, 'data', 'moves.js')).BattleMovedex);
const REQUIRED_MOVES = requiredMovesFrom(require(path.join(ROOT, 'data', 'pokedex.js')).BattlePokedex);
// Same deal for the C-tier Tera lock (see AUTO_TERA below and test/roster-tera.test.js).
const TERA_LIB = fs.readFileSync(path.join(__dirname, '..', 'lib', 'roster-tera.js'), 'utf8');

// Same deal for the remembered login (see AUTOLOGIN below and test/auto-login.test.js).
const LOGIN_LIB = fs.readFileSync(path.join(__dirname, '..', 'lib', 'auto-login.js'), 'utf8');

const BATTLE_SERVER_HEAD = BATTLE_PORT
  ? `<script>var Config = { server: { id: 'showdown', host: location.hostname, port: ${BATTLE_PORT}, httpport: ${BATTLE_PORT}, altport: ${BATTLE_PORT}, registered: false } };</script>
`
  : '';

const CAPTURE_HEAD = `${BATTLE_SERVER_HEAD}<script>${LOGIN_LIB}</script>
<script>
(function () {
  zstLogin.rememberName(window);
  var q = new URLSearchParams(location.search);
  if (q.has('name')) {
    var rk = q.get('rk') || '';
    try { if (rk) localStorage.setItem('zst_rk', rk); else localStorage.removeItem('zst_rk'); } catch (e) {}
  }
})();
</script>
<script>${SEED_LIB}</script>
<script>
(function () {
  // Seed matchup weeks (blank) + demo teams (filled) into localStorage before the
  // client loads teams from it. All the rules live in seedTeams (lib/seed-teams.js).
  // ?matchups = [{w: week, o: opponentName}]; ?demo = [{player, team}].
  try {
    var q = new URLSearchParams(location.search);
    var matchups = []; try { var mp = q.get('matchups'); if (mp) matchups = JSON.parse(mp) || []; } catch (e) {}
    var season = q.get('season') || '';
    var demo = []; try { var dm = q.get('demo'); if (dm) demo = JSON.parse(dm) || []; } catch (e) {}
    if ((matchups.length || demo.length) && typeof seedTeams === 'function') {
      var raw = ''; try { raw = localStorage.getItem('showdown_teams') || ''; } catch (e) {}
      var res = seedTeams(raw, { matchups: matchups, demo: demo, folder: season });
      if (res.changed) { try { localStorage.setItem('showdown_teams', res.text); } catch (e) {} }
    }
  } catch (e) {}
})();
</script>`;

const AUTOLOGIN = `
<script>
(function () {
  try {
    if (window.__zstName) zstLogin.startAutoLogin(window, window.__zstName);
  } catch (e) { /* never break the client over auto-login */ }
})();
</script>`;

// Lock coaches to their Discord identity. The teambuilder auto-logs a coach in
// as their Discord name (see AUTOLOGIN), so the client's name controls must not
// let them log out (which drops them to an anonymous Guest and breaks their
// identity across battles/teambuilder) or rename to something else. The
// OptionsPopup (the cog / name popup) renders a "Change name" and a "Log out"
// button in its buttonbar; hide both. Everything else in that popup, the
// avatar/portrait picker, sound, timestamps and other prefs, is untouched, so
// coaches can still customise their trainer sprite.
//
// Scoped to `.ps-popup` so only the popup's controls are hidden: the userbar's
// own "Choose name" button (same name="login") stays as a recovery path if
// auto-login ever fails. "Log out" only appears in the popup anyway. The
// LoginPopup's submit is an unnamed type="submit", so it is unaffected.
const LOCK_IDENTITY = `<style>.ps-popup button[name="logout"], .ps-popup button[name="login"] { display: none !important; }</style>`;

// Restrict the format pickers to the league's formats. The client parses the server's
// |formats| list into window.BattleFormats, each entry carrying searchShow /
// challengeShow / tournamentShow flags the format popups filter on. We wrap
// app.parseFormats so that after every parse only the allowed ids keep those flags
// (everything else is hidden from the Battle! / find-a-battle picker, the challenge
// picker, and tournaments). Which allowed format a dropdown starts on is decided in
// client-mainmenu.js itself (lib/client-format-default.js, applied in load()). The
// allowed formats are defined in showdown-config/custom-formats.js; the self-hosted
// client only surfaces our custom formats + random battles, so a built-in custom
// game would never appear here. The teambuilder's own format list is unaffected.
const FORMAT_ALLOW = ['gen9championsnatdexzstseason4', 'gen9championsnatdexscrims', 'gen9championsnatdexrandomzst'];
// FORMAT_ALLOW as a { formatid: 1 } object literal, for the injected scripts.
const FORMAT_ALLOW_SET = JSON.stringify(FORMAT_ALLOW.reduce((o, id) => (o[id] = 1, o), {}));
const FORMAT_FILTER = `<script>
(function(){
  var ALLOW = ${FORMAT_ALLOW_SET};
  function sanitize(){
    var BF = window.BattleFormats; if (!BF) return;
    for (var id in BF){ var f = BF[id]; if (!f) continue;
      var ok = !!ALLOW[id]; f.searchShow = ok; f.challengeShow = ok; f.tournamentShow = ok; }
  }
  function hook(){
    if (!window.app || typeof app.parseFormats !== 'function') return false;
    if (!app.__zstFormatFilter){
      var orig = app.parseFormats;
      app.parseFormats = function(){ var r = orig.apply(this, arguments); sanitize(); return r; };
      app.__zstFormatFilter = true;
    }
    sanitize(); // formats may already have been parsed before we hooked
    return true;
  }
  var iv = setInterval(function(){ if (hook()) clearInterval(iv); }, 150);
  setTimeout(function(){ clearInterval(iv); }, 30000);
})();
</script>`;

// Stamp a C-tier pick's drafted Tera type onto every set in the teambuilder. Each coach
// draws a fixed Tera type for their C-tier mons and the format's validator enforces it,
// so there is no choice to make: any C-tier set the coach builds should already carry
// its drafted type, however the set got there.
//
// We fetch the season roster (every coach's picks, via the same-origin
// /zst-season-roster proxy) into a species -> tera map (draftedTeraMap, inlined from
// TERA_LIB), then stamp it on at the three points a set can change: setPokemon (which
// DELETES teraType when it swaps species), and the room's save + update, which every
// other route funnels through (Import/Export, a pasted set, a sample set, a reorder).
// Both league formats are stamped: a ZST team only validates with the coach's own picks,
// and a scrim may bring any coach's. Non-C picks and undrafted species are left untouched.
const AUTO_TERA = `<script>${TERA_LIB}</script>
<script>
(function () {
  var FORMATS = ${FORMAT_ALLOW_SET};
  var TERA = {};        // speciesid -> drafted Tera type, C-tier picks only
  var loaded = false;   // nothing is stamped until the roster is actually in

  function load() {
    fetch('/zst-season-roster', { cache: 'no-store' }).then(function (r) { return r.json(); }).then(function (d) {
      if (!d || !d.mons) return;
      TERA = window.zstDraftedTeraMap(d.mons);
      loaded = true;
      refresh(); // a team opened before the roster landed still gets stamped
    }).catch(function () {});
  }

  function isLeague(room) {
    try { return !!(room && room.curTeam && FORMATS[room.curTeam.format]); }
    catch (e) { return false; }
  }

  // Returns the indices changed, so callers can skip a redraw when nothing moved.
  function stamp(room) {
    if (!loaded || !isLeague(room)) return [];
    try { return window.zstApplyDraftedTera(room.curSetList, TERA); } catch (e) { return []; }
  }

  function refresh() {
    try {
      for (var id in app.rooms) {
        var room = app.rooms[id];
        if (!room || !room.curSetList) continue;
        if (stamp(room).length) { room.save(); if (room.update) room.update(); }
      }
    } catch (e) {}
  }

  function patch() {
    var R = window.TeambuilderRoom;
    if (!R || !R.prototype || typeof R.prototype.setPokemon !== 'function') return false;
    if (R.prototype.__zstAutoTera) return true;

    // setPokemon resets the set ("if (set.teraType) delete set.teraType"), so re-stamp
    // right after it and redraw the set's summary line.
    var setPokemon = R.prototype.setPokemon;
    R.prototype.setPokemon = function (val, selectNext) {
      setPokemon.call(this, val, selectNext);
      if (stamp(this).length) { try { this.updateSetTop(); this.save(); } catch (e) {} }
    };

    // Stamp BEFORE the original save/update runs: the team that gets persisted and the
    // Tera type the coach reads off the screen are then both the drafted one, with no
    // extra redraw and no re-entry.
    ['save', 'update'].forEach(function (method) {
      var orig = R.prototype[method];
      if (typeof orig !== 'function') return;
      R.prototype[method] = function () {
        stamp(this);
        return orig.apply(this, arguments);
      };
    });

    R.prototype.__zstAutoTera = true;
    return true;
  }

  load();
  var iv = setInterval(function () { if (patch()) clearInterval(iv); }, 150);
  setTimeout(function () { clearInterval(iv); }, 30000);
})();
</script>`;

// Restrict the ZST Season 4 teambuilder's species picker to the coach's drafted
// roster. We fetch the roster (same-origin /zst-roster proxy) and map each pick's slug
// to the base species the builder offers (rosterSpeciesIds, inlined from ROSTER_LIB).
//
// The classic teambuilder's "add pokemon" (+) list AND its species text search both
// flow through DexSearch.find (oldclient/search.js -> engine.find(query) -> reads
// engine.results): an empty query is the browse list, a typed query is the text
// search. So we wrap DexSearch.find and, for a pokemon search in the ZST format, keep
// only drafted mons in this.results (dropping undrafted mons AND the ability/move/type
// filter chips, since the coach should see just their team). Filtering the OUTPUT each
// call sidesteps the per-search result cache. Fail OPEN: no roster / no match / a fetch
// error leaves the normal list, because the format's validateTeam blocks any undrafted
// mon at battle time regardless of the picker.
const ROSTER_RESTRICT = `<script>${ROSTER_LIB}</script>
<script>window.__zstRequiredMoves = ${JSON.stringify(REQUIRED_MOVES)};</script>
<script>
(function () {
  var TAG = '[zst-roster]';
  function dbg(msg) { try { console.log(TAG, msg); } catch (e) {} } // console breadcrumbs
  // Two allow-sets, chosen by the team's format in the search hook below:
  //  ALLOWED_OWN    - the coach's OWN drafted mons (ZST Season 4, a league team).
  //  ALLOWED_SEASON - every mon owned by ANY coach (Scrims, free practice).
  var ALLOWED_OWN = null, ALLOWED_SEASON = null;
  var NICKNAMES = null;   // the coach's own picks' nicknames, by species id
  var FORMATS = ${FORMAT_ALLOW_SET};
  var MONS = null;        // coach's own roster mons, held until window.Dex loads (CDN, async)
  var MONS_SEASON = null; // season-wide owned mons
  var tried = {};         // name -> 1, so each candidate is fetched at most once
  function isGuest(x) { x = ('' + x).toLowerCase(); return !x || x === 'guest' || /^guest[0-9]/.test(x); }
  function nameCandidates() {
    // Try EVERY name we can see, because Showdown sanitises the login (drops '.', etc.)
    // so the logged-in name, the ?name= value, and the DB's stored name can all differ.
    // Whichever one the roster endpoint matches wins.
    var c = [];
    try { if (window.app && app.user && app.user.get) { var u = app.user.get('userid'), n = app.user.get('name'); if (!isGuest(u)) c.push(u); if (!isGuest(n)) c.push(n); } } catch (e) {}
    if (window.__zstName) c.push(window.__zstName);
    return c.filter(function (x, i) { return x && !isGuest(x) && c.indexOf(x) === i; });
  }
  function fetchRosters() {
    if (!MONS) {
      var cands = nameCandidates();
      if (!fetchRosters._logged) { fetchRosters._logged = 1; if (cands.length) dbg('name candidates: ' + JSON.stringify(cands)); }
      cands.forEach(function (name) {
        if (tried[name]) return;
        tried[name] = 1;
        var rk = ''; try { rk = localStorage.getItem('zst_rk') || ''; } catch (e) {}
        fetch('/zst-roster?name=' + encodeURIComponent(name) + (rk ? '&key=' + encodeURIComponent(rk) : ''), { cache: 'no-store' }).then(function (r) { return r.json(); }).then(function (d) {
          dbg('roster for "' + name + '" -> found=' + (d && d.found) + ' mons=' + (d && d.mons ? d.mons.length : 0));
          if (!MONS && d && d.found && d.mons && d.mons.length) MONS = d.mons; // first match wins
        }).catch(function (e) { delete tried[name]; dbg('fetch failed for "' + name + '" ' + e); });
      });
    }
    if (!MONS_SEASON && !fetchRosters._season) {
      fetchRosters._season = 1; // season roster needs no name; fetch once
      fetch('/zst-season-roster', { cache: 'no-store' }).then(function (r) { return r.json(); }).then(function (d) {
        dbg('season roster -> mons=' + (d && d.mons ? d.mons.length : 0));
        if (d && d.mons && d.mons.length) MONS_SEASON = d.mons;
      }).catch(function (e) { fetchRosters._season = 0; dbg('season fetch failed ' + e); });
    }
  }
  function build(mons) {
    if (!mons || !window.Dex || !window.Dex.species || !window.rosterSpeciesIds) return null;
    var ids = window.rosterSpeciesIds(mons, function (slug) { return window.Dex.species.get(slug); }, window.__zstRequiredMoves);
    return (ids && Object.keys(ids).length) ? ids : null;
  }
  function computeAllowed() {
    if (!ALLOWED_OWN && MONS) { var a = build(MONS); if (a) { ALLOWED_OWN = a; window.__zstAllowed = a; dbg('own restriction ACTIVE (' + Object.keys(a).length + ' mons)'); } }
    if (!NICKNAMES && MONS && window.Dex && window.Dex.species) NICKNAMES = window.zstRosterNicknames(MONS, function (slug) { return window.Dex.species.get(slug); }, window.__zstRequiredMoves);
    if (!ALLOWED_SEASON && MONS_SEASON) { var b = build(MONS_SEASON); if (b) { ALLOWED_SEASON = b; window.__zstAllowedSeason = b; dbg('season restriction ACTIVE (' + Object.keys(b).length + ' mons)'); } }
  }
  function isScrims(fmt) { return ('' + (fmt || '')).toLowerCase().indexOf('scrims') >= 0; }
  function installHook() {
    var D = window.DexSearch;
    if (!D || !D.prototype || typeof D.prototype.find !== 'function') return false;
    if (D.prototype.__zstRoster) return true;
    var origFind = D.prototype.find;
    var logged = {};
    D.prototype.find = function (query) {
      var ret = origFind.call(this, query);
      try {
        var ts = this.typedSearch;
        if (ts && ts.searchType === 'pokemon') {
          window.__zstFmt = ts.format;
          // Scrims picks from the season-wide owned pool; every other league format
          // (ZST) is limited to the coach's own team. Filtering the OUTPUT each call
          // sidesteps the per-search result cache.
          var scrims = isScrims(ts.format);
          var allowed = scrims ? ALLOWED_SEASON : ALLOWED_OWN;
          var before = Array.isArray(this.results) ? this.results.length : -1;
          if (allowed && Array.isArray(this.results)) {
            this.results = window.filterPokemonResults(this.results, allowed);
          }
          if (!logged[ts.format || '']) { logged[ts.format || ''] = 1; dbg('pokemon search: format=' + JSON.stringify(ts.format) + ' scrims=' + scrims + ' restricting=' + !!allowed + ' rows ' + before + '->' + (Array.isArray(this.results) ? this.results.length : -1)); }
        }
      } catch (e) { dbg('filter error ' + e); }
      return ret;
    };
    D.prototype.__zstRoster = true;
    dbg('DexSearch hook installed');
    return true;
  }
  // Adding a drafted mon to a league team names it after the coach's nickname for that
  // pick. setPokemon blanks set.name on every species change, so a set whose species
  // just changed has no name the coach typed.
  function installNicknames() {
    var R = window.TeambuilderRoom;
    if (!R || !R.prototype || typeof R.prototype.setPokemon !== 'function') return false;
    if (R.prototype.__zstNicknames) return true;
    var setPokemon = R.prototype.setPokemon;
    R.prototype.setPokemon = function (val, selectNext) {
      var before = this.curSet && this.curSet.species;
      setPokemon.call(this, val, selectNext);
      try {
        if (!NICKNAMES || !this.curTeam || !FORMATS[this.curTeam.format] || !this.curSet || this.curSet.species === before) return;
        if (window.zstApplyNickname(this.curSet, NICKNAMES)) { this.updateSetTop(); this.save(); }
      } catch (e) { dbg('nickname error ' + e); }
    };
    R.prototype.__zstNicknames = true;
    return true;
  }
  // The Pokemon search list shows a nicknamed pick by its nickname, the species under it.
  function installSearchNicknames() {
    var S = window.BattleSearch;
    if (!S || !S.prototype || typeof S.prototype.renderPokemonRow !== 'function' || typeof S.prototype.setType !== 'function') return false;
    if (S.prototype.__zstNicknames) return true;
    // The typed search keeps only a shortened format id, so note the team's own.
    var setType = S.prototype.setType;
    S.prototype.setType = function (type, format) {
      this.__zstFormat = format;
      return setType.apply(this, arguments);
    };
    var renderPokemonRow = S.prototype.renderPokemonRow;
    S.prototype.renderPokemonRow = function (pokemon) {
      var html = renderPokemonRow.apply(this, arguments);
      try {
        if (!NICKNAMES || !pokemon || !FORMATS[this.__zstFormat]) return html;
        return window.zstNicknameSearchRow(html, NICKNAMES[window.zstTbID(pokemon.name)]);
      } catch (e) { dbg('search nickname error ' + e); return html; }
    };
    S.prototype.__zstNicknames = true;
    return true;
  }
  // Poll: (re)fetch as the live login name resolves (auto-login runs async, esp. after
  // a hard refresh), build the allow-sets once rosters + Dex are ready, install the hook.
  var iv = setInterval(function () {
    fetchRosters();
    computeAllowed();
    var hooked = installHook() && installNicknames() && installSearchNicknames();
    if (hooked && ALLOWED_OWN && ALLOWED_SEASON && NICKNAMES) clearInterval(iv);
  }, 300);
  setTimeout(function () { clearInterval(iv); }, 120000);
})();
</script>`;

const NICKNAME_STYLE = `<style>
.utilichart .pokemonnamecol.zst-nickcol { padding-top: 2px; height: 27px; }
.zst-nickcol .zst-nick, .zst-nickcol .zst-nickreal { display: block; overflow: hidden; text-overflow: ellipsis; }
.zst-nickcol .zst-nick { line-height: 14px; }
.zst-nickcol .zst-nickreal { font-style: italic; font-size: 8pt; line-height: 12px; opacity: .75; }
</style>`;

// Land a coach in the TEAMBUILDER, not the text lobby, when the draft app's
// Teambuilder tab opens this client at /teambuilder. On desktop the teambuilder is a
// SIDE room shown alongside the main menu, so you always see it. On a narrow (mobile)
// screen only ONE room is visible at a time, and the classic client (on a self-hosted
// host) adds a background `lobby` chat room at boot; a focus that lands there just
// after the route is dispatched leaves the coach staring at an empty lobby instead of
// the builder they tapped. So: capture that we were opened FOR the teambuilder, force
// it focused once it exists, and hold that focus through the brief boot window against
// any non-user steal, then stop the moment the coach navigates themselves (e.g. tapping
// Home to queue a battle), so we never trap them. Keyed off the initial pathname since
// later navigation rewrites it.
const FOCUS_TEAMBUILDER = `<script>
/* [zst-focus-teambuilder] */
(function () {
  var openedForTeambuilder;
  try { openedForTeambuilder = /(^|\\/)teambuilder(\\/|$)/.test(location.pathname); } catch (e) { return; }
  if (!openedForTeambuilder) return; // opened for something else (a battle) — leave routing alone
  var focused = false, interacted = false;
  // Any deliberate tap/keypress inside the client means the coach is driving now; stop
  // re-asserting so we don't yank them back off the main menu when they want to battle.
  ['pointerdown', 'touchstart', 'keydown'].forEach(function (ev) {
    try { document.addEventListener(ev, function () { interacted = true; }, { capture: true, once: true }); } catch (e) {}
  });
  var iv = setInterval(function () {
    if (!window.app || !app.rooms || !app.rooms['teambuilder']) return;
    var tb = app.rooms['teambuilder'];
    var visible = (app.curRoom === tb || app.curSideRoom === tb);
    if (!focused) { if (!visible) app.focusRoom('teambuilder'); focused = true; return; } // initial landing
    if (interacted) { clearInterval(iv); return; }        // respect the coach's own navigation
    if (!visible) app.focusRoom('teambuilder');           // undo a boot autojoin steal (mobile)
  }, 150);
  setTimeout(function () { clearInterval(iv); }, 8000);
})();
</script>`;

const CUSTOM_MEGAS = (() => { try { return require('../showdown-config/custom-megas.js'); } catch { return { Pokedex: {} }; } })();

// Teach the CLIENT dex the league's custom megas at runtime. The client loads species
// (pokedex.js) and items (items.js) from the official CDN, which has no custom megas,
// so the teambuilder can't render "Mega Floette" et al. We Object.assign the custom
// species + mega stones (from custom-megas.js, the same data merged into the SERVER
// dex) into the client's global tables once they exist, then drop the client Dex's
// memoised lookups so the new entries resolve. Format is identical to the client's own
// pokedex/items entries (verified), so they render with real stats/sprite.
const CUSTOM_DEX = (() => {
  const pd = JSON.stringify(CUSTOM_MEGAS.Pokedex || {});
  const it = JSON.stringify(CUSTOM_MEGAS.Items || {});
  return `<script>
(function () {
  var PD = ${pd}, IT = ${it};
  function merge() {
    if (!window.BattlePokedex) return false;
    for (var k in PD) if (!window.BattlePokedex[k]) window.BattlePokedex[k] = PD[k];
    if (window.BattleItems) { for (var j in IT) if (!window.BattleItems[j]) window.BattleItems[j] = IT[j]; }
    // Drop the Dex's memoised species/items so the new entries resolve. The cache is a
    // single object with capitalised sub-tables (Dex.cache.Species / .Items); reset those
    // sub-tables, NOT Dex.cache itself (get() reads this.cache.Species[id] and would throw).
    // gen9 formats use the base Dex (Dex.mod('gen9') returns it), so this one covers them.
    try { var D = window.Dex; if (D && D.cache) { D.cache.Species = {}; D.cache.Items = {}; } } catch (e) {}
    return true;
  }
  var iv = setInterval(function () { if (merge()) clearInterval(iv); }, 100);
  setTimeout(function () { clearInterval(iv); }, 30000);
})();
</script>`;
})();
// The megas newer than our pinned client draw from the sprites patch-client-sprites.js
// keeps in sprites/ (its manifest says which exist; lib/mega-sprites.js picks one), so
// the battle, the teambuilder and the icons show Showdown's own art served from here.
// The DOM net catches any sprite <img> a path we did not wrap still points elsewhere.
const MEGA_LIB = fs.readFileSync(path.join(__dirname, '..', 'lib', 'mega-sprites.js'), 'utf8');
const MEGA_MANIFEST = path.join(ROOT, 'sprites', 'mega-sprites.json');

function megaSpriteFix() {
  let manifest;
  try { manifest = fs.readFileSync(MEGA_MANIFEST, 'utf8'); }
  catch { return ''; }
  return `<script>${MEGA_LIB}</script>
<script>
(function () {
  var M = ${manifest.trim()};
  var R = window.megaSprites;
  function ID(s) { return ('' + (s || '')).toLowerCase().replace(/[^a-z0-9]/g, ''); }
  function animated(D) { return !D.prefs('noanim') && !D.prefs('nogif') && !D.prefs('bwgfx'); }
  function teambuilder(pokemon) {
    var entry = pokemon && !window.Dex.afdMode && M.megas[ID(pokemon.species || pokemon)];
    return entry ? R.resolveTeambuilderSprite(entry, !!pokemon.shiny) : null;
  }
  try {
    document.addEventListener('error', function (e) {
      var img = e.target;
      if (!img || img.tagName !== 'IMG' || img.__megaFixed) return;
      var m = /\\/sprites\\/([a-z0-9-]+)\\/([a-z0-9-]+)\\.(?:gif|png)/.exec(img.src || '');
      var entry = m && M.megas[ID(m[2])];
      var r = entry && R.resolveBattleSprite(entry, { front: m[1].indexOf('back') < 0, shiny: m[1].indexOf('shiny') >= 0, animated: true });
      if (r) { img.__megaFixed = 1; img.src = r.url; img.removeAttribute('srcset'); }
    }, true);
  } catch (e) {}
  function patch() {
    var D = window.Dex;
    if (!D) return false;
    var pr = Object.getPrototypeOf(D);
    if (!pr || typeof pr.getSpriteData !== 'function') return false;
    if (pr.__megaSprites) return true;
    var sprite = pr.getSpriteData, tbData = pr.getTeambuilderSpriteData, tb = pr.getTeambuilderSprite, icon = pr.getPokemonIcon;
    pr.getSpriteData = function (pokemon, isFront, options) {
      var data = sprite.apply(this, arguments);
      try {
        if (D.afdMode || (options && options.afd)) return data;
        var forme = (window.Pokemon && pokemon instanceof window.Pokemon) ? pokemon.getSpeciesForme() : pokemon;
        var entry = M.megas[ID(forme)];
        var r = entry && R.resolveBattleSprite(entry, { front: !!isFront, shiny: !!data.shiny, animated: animated(D) });
        if (r) { data.url = r.url; data.w = r.w; data.h = r.h; data.pixelated = r.pixelated; }
      } catch (e) {}
      return data;
    };
    pr.getTeambuilderSpriteData = function (pokemon) {
      var data = tbData.apply(this, arguments);
      try { var r = teambuilder(pokemon); if (r) data.pixelated = r.pixelated; } catch (e) {}
      return data;
    };
    pr.getTeambuilderSprite = function (pokemon, dex, xOffset, yOffset) {
      try {
        var r = teambuilder(pokemon);
        if (r) return 'background-image:url(' + r.url + ');background-position:' + (r.x + (xOffset || 0)) + 'px ' + (r.y + (yOffset || 0)) +
          'px;background-repeat:no-repeat;background-size:' + r.w + 'px ' + r.h + 'px';
      } catch (e) {}
      return tb.apply(this, arguments);
    };
    pr.getPokemonIcon = function () {
      var css = icon.apply(this, arguments);
      return M.iconSheet ? css.replace(/url\\([^)]*sprites\\/pokemonicons-sheet\\.png[^)]*\\)/, 'url(/sprites/pokemonicons-sheet.png?v=' + M.iconSheet.v + ')') : css;
    };
    pr.__megaSprites = true;
    return true;
  }
  if (!patch()) {
    var iv = setInterval(function () { if (patch()) clearInterval(iv); }, 150);
    setTimeout(function () { clearInterval(iv); }, 30000);
  }
})();
</script>`;
}

// path -> { mtimeMs, raw, gz }, files don't change at runtime, so cache the
// gzipped bytes after the first hit instead of recompressing 15 MB per request.
const cache = new Map();

function load(file) {
  const stat = fs.statSync(file); // throws if missing → caught by caller
  const hit = cache.get(file);
  if (hit && hit.mtimeMs === stat.mtimeMs) return hit;
  let raw = fs.readFileSync(file);
  const ext = path.extname(file);
  // The SPA shell is served for every client-side route. This shell has no
  // <head>/<body>, it goes straight to <meta>/<script> tags. Inject CAPTURE_HEAD
  // before the FIRST <script> so it grabs ?name before any client script can
  // strip the query string, and append AUTOLOGIN after the client scripts so it
  // runs last, once `app` exists.
  if (path.basename(file) === 'index-old.html') {
    let html = raw.toString('utf8');
    // Insert before the first EXTERNAL script (`<script ... src=`). The very
    // first <script> in this shell is inside an `<!--[if lte IE 8]>` conditional
    // comment, so a naive `<script` match would bury CAPTURE_HEAD in a block
    // modern browsers never run. The first external script is the earliest real
    // client JS, so running just before it still beats the query-string strip.
    html = html.replace(/<script[^>]*\bsrc=/i, CAPTURE_HEAD + '\n$&') + AUTOLOGIN + '\n' + LOCK_IDENTITY + '\n' + CUSTOM_DEX + '\n' + megaSpriteFix() + '\n' + AUTO_TERA + '\n' + FORMAT_FILTER + '\n' + ROSTER_RESTRICT + '\n' + NICKNAME_STYLE + '\n' + FOCUS_TEAMBUILDER + '\n' + ORIGIN_TOOLTIP + '\n' + leagueBans() + '\n';
    // Cache-bust our LOCAL patched data files by their mtime. Their ?v= in the shell
    // is a hardcoded constant that never moves when patch-client-tiers.js rewrites the
    // file, so browsers (and Cloudflare) would serve the stale bytes forever. Stamping
    // the version with the file's mtime makes every re-patch a new URL, so a fix lands
    // on the next load with no manual version bump.
    html = html.replace(/\/data\/(search-index|teambuilder-tables)\.js\?v=\d+/g, (whole, name) => {
      try { return `/data/${name}.js?v=${Math.floor(fs.statSync(path.join(ROOT, 'data', `${name}.js`)).mtimeMs)}`; }
      catch { return whole; }
    });
    html = rewriteCdnAssets(html, (p) => fs.existsSync(path.join(ROOT, p)));
    const withPrefixes = injectDexPrefixes(html, SHOWDOWN_CDN);
    if (withPrefixes === html)
      console.error('[serve-client] index-old.html has no js/battledata.js script tag: type icons, item icons and sprites will 404 (Dex.resourcePrefix is not pointed at the CDN).');
    raw = Buffer.from(withPrefixes, 'utf8');
  }
  if (file === MAINMENU_FILE) {
    const { text, missing } = patchMainMenu(raw.toString('utf8'));
    if (missing.length)
      console.error(`[serve-client] client-mainmenu.js changed upstream: could not patch ${missing.join(', ')}; serving it unpatched, so format dropdowns start on Random Battle.`);
    else
      raw = Buffer.from(text, 'utf8');
  }
  if (file === STORAGE_FILE) {
    const { text, count } = storageOriginFollowsProtocol(raw.toString('utf8'));
    if (count === 0)
      console.error('[serve-client] js/oldclient/storage.js changed upstream: no Storage.origin = "https://" + Config.routes.client left to follow the page protocol; serving it unpatched, so over plain http on localhost the team list never loads and the insecure-teambuilding warning shows.');
    else
      raw = Buffer.from(text, 'utf8');
  }
  if (ORIGIN_ASSET_FILES.has(file)) {
    const { text, count } = originRelativeAssets(raw.toString('utf8'));
    if (count === 0)
      console.error(`[serve-client] ${path.relative(ROOT, file)} changed upstream: no "https://" + Config.routes.client left to make origin-relative; serving it unpatched, so its sprites, sounds and sets break on localhost.`);
    else
      raw = Buffer.from(text, 'utf8');
  }
  const gz = COMPRESSIBLE.has(ext) ? zlib.gzipSync(raw, { level: 6 }) : null;
  const entry = { mtimeMs: stat.mtimeMs, raw, gz, ext };
  // The shell is the one file we REWRITE, and the rewrites above read OTHER files:
  // the mega sprite manifest, the patched data files' mtimes, and which scripts exist on disk. A client rebuild
  // changes those without touching index-old.html, so a cached shell would keep
  // pointing browsers at a stale ?v= or at a script the rebuild deleted. It is 60 KB,
  // so rebuild it per request rather than cache a copy that can go wrong. Everything
  // else, including the 15 MB tier data this cache exists for, still caches.
  if (path.basename(file) === 'index-old.html') return entry;
  cache.set(file, entry);
  return entry;
}

// The league's move and item bans synced from the site; nothing is injected until the
// first sync has written the file.
function leagueBans() {
  let bans;
  try { bans = JSON.parse(fs.readFileSync(LEAGUE_BANS_FILE, 'utf8')); } catch { return ''; }
  return leagueBansScript(expandBans(bans, MOVE_ALIASES));
}

// Keeps the teambuilder's league tiers in step with the site (lib/tier-sync.js).
// TIER_SYNC=off skips it, for a test that must not touch the shared client.
const tierSync = process.env.TIER_SYNC === 'off' ? null : startTierSync({ apiBase: API_BASE, bansFile: LEAGUE_BANS_FILE });

http.createServer((req, res) => {
  let url = decodeURIComponent((req.url || '/').split('?')[0]);

  // The site pings this after a tier edit. It carries no data: it only makes the sync
  // fetch the site's tiers now instead of at the next 30 minute tick.
  if (url === '/tiers/refresh' && req.method === 'POST') {
    if (tierSync) tierSync.refresh();
    res.writeHead(204).end();
    return;
  }

  // Stand in for the Showdown login server's action.php. We don't run one; the
  // battle server uses `noguestsecurity`, so coaches log in by name via the
  // teambuilder's `/trn <name>,0,` auto-login. But the classic client, on every
  // `|challstr|`, POSTs `act=upkeep` here and sets `app.user.loaded = true` ONLY
  // in that request's SUCCESS callback (client.js receiveChallstr). With no
  // login server the POST 404s, `loaded` never flips, and the top-left userbar
  // is stuck on a disabled "Loading…" button forever (client-topbar.js:
  // `if (!app.user.loaded) buf = 'Loading…'`). Reply with a minimal "no session"
  // upkeep body so `loaded` flips true and the userbar renders; the `/trn`
  // auto-login then names the coach. The leading `]` is the anti-JSON-hijack
  // prefix the client's Storage.safeJSON strips. A non-empty body is required:
  // safeJSON bails on an empty response, which would leave `loaded` false.
  if (url.endsWith('/action.php')) {
    const body = ']' + JSON.stringify({ username: '', loggedin: false, assertion: '' });
    res.writeHead(200, {
      'content-type': 'application/json; charset=utf-8',
      'cache-control': 'no-cache',
      'access-control-allow-origin': '*',
    });
    res.end(body);
    return;
  }

  // Same-origin proxy for the coach's draft roster, so the auto-Tera patch (see
  // AUTO_TERA) can fetch it without a cross-origin call to the .NET API.
  if (url === '/zst-roster') {
    const params = new URL(req.url, 'http://x').searchParams;
    const name = params.get('name') || '';
    const key = params.get('key');
    fetch(`${API_BASE}/api/showdown/roster/${encodeURIComponent(name)}${key ? `?key=${encodeURIComponent(key)}` : ''}`)
      .then((r) => r.text())
      .then((body) => {
        res.writeHead(200, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-cache' });
        res.end(body);
      })
      .catch(() => { res.writeHead(200, { 'content-type': 'application/json' }); res.end('{"found":false}'); });
    return;
  }

  // Same-origin proxy for the SEASON roster (every mon owned by any coach), for the
  // Scrims picker restriction and the auto-Tera stamp. Same public data, server-to-server here.
  if (url === '/zst-season-roster') {
    fetch(`${API_BASE}/api/showdown/season-roster`)
      .then((r) => r.text())
      .then((body) => {
        res.writeHead(200, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-cache' });
        res.end(body);
      })
      .catch(() => { res.writeHead(200, { 'content-type': 'application/json' }); res.end('{"mons":[]}'); });
    return;
  }

  if (url.endsWith('/')) url += 'index-old.html';
  const file = path.join(ROOT, url);
  if (!file.startsWith(ROOT)) { res.writeHead(403).end(); return; }

  let entry;
  try { entry = load(file); }
  catch {
    // Extensionless paths (e.g. /teambuilder) are client-side routes → serve the
    // SPA (index-old.html). A missing sprite, sound or set file is the CDN's to
    // serve; any other missing asset (with an extension) is a real 404.
    if (!path.extname(url)) {
      try { entry = load(path.join(ROOT, 'index-old.html')); }
      catch { console.log('404', req.url); res.writeHead(404).end(); return; }
    } else {
      const cdnUrl = cdnFallbackUrl(req.url || '', SHOWDOWN_CDN);
      if (cdnUrl) {
        console.log('302', req.url);
        res.writeHead(302, { location: cdnUrl, 'cache-control': CDN_REDIRECT_CACHE }).end();
        return;
      }
      console.log('404', req.url); res.writeHead(404).end(); return;
    }
  }
  console.log('200', req.url);

  const headers = {
    'content-type': MIME[entry.ext] || 'application/octet-stream',
    // No-cache while we're actively patching the client, otherwise Cloudflare
    // caches our edited files for an hour and changes don't show. A sprite asked for
    // by content hash (?v=, see megaSpriteFix) never changes under that URL.
    'cache-control': VERSIONED_SPRITE.test(req.url || '') ? IMMUTABLE : 'no-cache',
  };
  const acceptsGzip = /\bgzip\b/.test(req.headers['accept-encoding'] || '');
  if (entry.gz && acceptsGzip) {
    headers['content-encoding'] = 'gzip';
    headers['vary'] = 'Accept-Encoding';
    res.writeHead(200, headers);
    res.end(entry.gz);
  } else {
    res.writeHead(200, headers);
    res.end(entry.raw);
  }
}).listen(PORT, '127.0.0.1', () => console.log(`[serve-client] http://127.0.0.1:${PORT} -> ${ROOT} (gzip on)`));
