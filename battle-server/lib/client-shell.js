'use strict';

// Point the Showdown client shell's script AND stylesheet tags at OUR copy of the
// client instead of hotlinking play.pokemonshowdown.com. Pure, so the tests drive the
// real index-old.html through the same code the server runs (see
// test/client-shell.test.js).
//
// index-old.html ships with most of its assets on `//play.pokemonshowdown.com/...`
// and only a handful (config.js, battledata.js, storage.js, client.js) on our own
// host. That mix is not a pinned version: the CDN is upstream's live deploy, so
// anything they ship runs immediately against our pinned files.
//
// It broke every battle in the league. Upstream rebuilt data/graphics.js around a new
// `eHTML(...)` helper that lives in their battledata.js; ours predates it, so
// BattleScene.reset threw `ReferenceError: eHTML is not defined`, the `new Battle()`
// inside client-battle.js's initialize never returned, and the battle room was never
// added to app.rooms. Both players and every spectator sat on a room that never
// appeared, while the server waited at team preview.
//
// The CSS drifted the same way. Upstream deleted the `.select.teamselect` layout
// (fixed height, nowrap, overflow hidden) and the `.teamselect strong/small/.picon`
// rules, replacing them with `.team.teamselect` ones the NEW client's markup uses.
// Our pinned classic client still renders `<button class="select teamselect">` with
// float:left icons, so those icons had nothing holding them: they wrapped and spilled
// out of the challenge/battle team button.
//
// The checkout under client/ is a complete, self-consistent client (our build made it,
// and patch-client-tiers.js / patch-client-tera.js patch it), so serve all of it and
// leave the CDN what we cannot serve: the images we keep no copy of, and the one file
// it runs as PHP.
//
// Those images are reached two ways, and config.js must keep Config.routes.client on
// our own host (so the client uses our default server), which points both at us:
//  - Dex.resourcePrefix and Dex.fxPrefix, built once in battledata.js from
//    Config.routes.client (type and item icons, sprites). injectDexPrefixes adds an
//    inline script right after battledata.js that points resourcePrefix at the CDN and
//    fxPrefix at our own origin (we keep fx/ on disk), so localhost keeps its port.
//  - Code that builds `https://` + Config.routes.client + path itself (battle
//    animations, sound, the teambuilder's data/sets). cdnFallbackUrl names the CDN copy
//    of any such missing /sprites/, /audio/ or /data/sets/ file, which the server
//    redirects to. Our patched megas and icon sheet live on disk, so they still win.
//    originRelativeAssets also makes those `https://` + routes.client expressions
//    `location.origin`, so on localhost they keep the port and scheme.
//  - storage.js's `Storage.origin`, which initPrefs compares with the page's protocol
//    and hostname to decide the page is same-origin. storageOriginFollowsProtocol makes
//    its scheme `location.protocol`, so plain http on loopback is same-origin instead of
//    waiting on an https crossdomain.php iframe that never loads (no teams, and the
//    insecure-teambuilding warning).

const SERVE_LOCALLY = /\.(js|css)$/;
const SHOWDOWN_CDN = process.env.SHOWDOWN_CDN || 'https://play.pokemonshowdown.com/';
const BATTLEDATA_TAG = /<script[^>]*\bsrc=(["'])(?:\/\/play\.pokemonshowdown\.com)?\/js\/battledata\.js\?[^"']*\1[^>]*><\/script>/i;
const CDN_FALLBACK_PATH = /^\/(?:sprites\/|audio\/|data\/sets\/)/;
const CLIENT_ORIGIN_EXPRESSION = /https:\/\/(["'])\s*\+\s*Config\.routes\.client\s*\+/g;
const STORAGE_ORIGIN_ASSIGNMENT = /Storage\.origin\s*=\s*(["'])https:\/\/\1\s*\+\s*Config\.routes\.client\s*;/g;
const FX_PATH = '/fx/';
const CDN_REDIRECT_CACHE = 'public, max-age=86400';

/**
 * @param {string} html            the client shell
 * @param {(p: string) => boolean} hasLocalFile  is this ROOT-relative path on disk?
 * @returns {string} the shell with every locally available .js/.css pointed at our host
 */
function rewriteCdnAssets(html, hasLocalFile) {
  // The quote either side is what keeps this off the absolute
  // `https://play.pokemonshowdown.com/...` URLs an injected script may carry in the
  // same string.
  return String(html).replace(/(["'])\/\/play\.pokemonshowdown\.com(\/[^"']*?)\1/g, (whole, quote, file) => {
    const clean = file.split('?')[0];
    // The shell also pulls js/oldclient/clean-cookies.php, which the CDN EXECUTES:
    // our copy is the PHP source, so serving it hands the browser "<?php" to parse
    // as a script. Extension-gating covers that and every image too.
    if (!SERVE_LOCALLY.test(clean) || !hasLocalFile(clean)) return whole;
    return quote + file + quote;
  });
}

/**
 * @param {string} html  the client shell
 * @param {string} cdn   the CDN origin the client's images come from
 * @returns {string} the shell with the Dex prefix script after battledata.js, or the
 *   shell unchanged when that tag is not there
 */
function injectDexPrefixes(html, cdn) {
  const resources = cdn.endsWith('/') ? cdn : cdn + '/';
  const script = `<script>Dex.resourcePrefix = ${JSON.stringify(resources)}; Dex.fxPrefix = location.origin + ${JSON.stringify(FX_PATH)};</script>`;
  return String(html).replace(BATTLEDATA_TAG, (tag) => tag + '\n' + script);
}

/**
 * @param {string} requestUrl  the request's path and query
 * @param {string} cdn         the CDN origin
 * @returns {string | null} the CDN URL for a missing image, audio or set file, else null
 */
function cdnFallbackUrl(requestUrl, cdn) {
  if (!CDN_FALLBACK_PATH.test(requestUrl)) return null;
  return cdn.replace(/\/+$/, '') + requestUrl;
}

/**
 * @param {string} js  client source
 * @returns {{ text: string, count: number }} the source with every
 *   `"https://" + Config.routes.client` made `location.origin`, and how many there were
 */
function originRelativeAssets(js) {
  let count = 0;
  const text = String(js).replace(CLIENT_ORIGIN_EXPRESSION, (whole, quote) => {
    count++;
    return `${quote} + location.origin +`;
  });
  return { text, count };
}

/**
 * @param {string} js  js/oldclient/storage.js source
 * @returns {{ text: string, count: number }} the source with
 *   `Storage.origin = 'https://' + Config.routes.client` made
 *   `location.protocol + '//' + Config.routes.client`, and how many there were
 */
function storageOriginFollowsProtocol(js) {
  let count = 0;
  const text = String(js).replace(STORAGE_ORIGIN_ASSIGNMENT, () => {
    count++;
    return "Storage.origin = location.protocol + '//' + Config.routes.client;";
  });
  return { text, count };
}

module.exports = {
  rewriteCdnAssets,
  originRelativeAssets,
  storageOriginFollowsProtocol,
  injectDexPrefixes,
  cdnFallbackUrl,
  SHOWDOWN_CDN,
  CDN_REDIRECT_CACHE,
};
