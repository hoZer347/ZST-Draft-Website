'use strict';

// Rewrites of Showdown's config/config.js, pure so test/showdown-config.test.js
// drives the same code scripts/showdown.js runs.

// Every type is listed: an omitted one defaults to 1.
const LEAN_SUBPROCESSES = 'exports.subprocesses = {network: 1, simulator: 1, validator: 1, verifier: 0, ' +
  'localartemis: 0, remoteartemis: 0, friends: 0, chatdb: 0, modlog: 0, pm: 0, battlesearch: 0, datasearch: 0};';

// Keep one network worker (several left connections stuck on "Loading"), the
// simulator and the validator out of process; the rest run in the main process.
// Drops the deprecated `exports.workers`, which would override `network`.
function leanSubprocesses(cfg) {
  return cfg
    .replace(/^(\/\/ \[draft-league\] single worker[^\n]*\n)?exports\.workers\s*=\s*\d+[^\n]*\n?/gm, '')
    .replace(/exports\.subprocesses\s*=\s*\{[\s\S]*?\n?\};/, LEAN_SUBPROCESSES);
}

module.exports = { leanSubprocesses, LEAN_SUBPROCESSES };
