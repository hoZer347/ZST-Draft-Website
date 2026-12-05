'use strict';

// Starts the classic client's format dropdowns on the last pick, or Random ZST, by rewriting client-mainmenu.js at serve time.

const { RANDOM_ZST_NAME, toId } = require('../showdown-config/custom-formats');

const LAST_FORMAT_PREF = 'zstlastformat';
const FALLBACK_FORMAT = toId(RANDOM_ZST_NAME);
const GUARD_TOKEN = '/*zst-format-default*/';

// Inlined into the client through toString(): ES5 only, nothing from module scope.
function pickFormat(formats, saved, fallback) {
  var candidates = [saved, fallback];
  for (var i = 0; i < candidates.length; i++) {
    var format = candidates[i] && formats && formats[candidates[i]];
    if (format && (format.searchShow || format.challengeShow)) return candidates[i];
  }
  return '';
}

const SITES = [
  {
    name: 'renderFormats default',
    pattern: /(\r?\n[ \t]*)(if \(!this\.curFormat\) \{)(\s*if \(BattleFormats\['gen9randombattle'\]\))/g,
    rewrite: (whole, lead, open, rest) => `${lead}if (!this.curFormat) this.curFormat = ${GUARD_TOKEN} (${pickFormat.toString()})(BattleFormats, Storage.prefs('${LAST_FORMAT_PREF}'), '${FALLBACK_FORMAT}');${lead}${open}${rest}`,
  },
  {
    name: 'FormatPopup.selectFormat remember',
    pattern: /(selectFormat: function \(format\) \{)(\r?\n)([ \t]*)(var \$form = [^\r\n]*;)/g,
    rewrite: (whole, head, newline, indent, form) => `${head}${newline}${indent}${form}${newline}${indent}${GUARD_TOKEN} if (!this.onselect && format) Storage.prefs('${LAST_FORMAT_PREF}', format);`,
  },
];

function patchMainMenu(source) {
  if (source.includes(GUARD_TOKEN)) return { text: source, missing: [] };
  const missing = [];
  let text = source;
  for (const site of SITES) {
    if ((text.match(site.pattern) || []).length !== 1) {
      missing.push(site.name);
      continue;
    }
    text = text.replace(site.pattern, site.rewrite);
  }
  return { text, missing };
}

module.exports = { LAST_FORMAT_PREF, FALLBACK_FORMAT, pickFormat, patchMainMenu };
