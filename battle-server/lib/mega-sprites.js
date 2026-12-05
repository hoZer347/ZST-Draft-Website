'use strict';

// Which local sprite the client shows for a mega Showdown added after our pinned client:
// the Legends Z-A megas and the gen-9 megas. scripts/patch-client-sprites.js downloads
// every set upstream has for them into the client's sprites/ folder and writes a
// manifest; serve-client.js inlines this SOURCE and the manifest into the page, so the
// browser and the Node tests run identical logic.
//
// A manifest entry: { spriteid, sets: { [set]: { w, h, v } }, anim: { front, back },
// art: { w, h, v } }. `anim` holds upstream's own animated dims (data/pokedex-mini.js),
// present only where Showdown itself picks the gif; `art` is the Z-A artwork kept for a
// mega Showdown has no sprite for at all.

(function (root, factory) {
  'use strict';
  var api = factory();
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  for (var k in api) if (Object.prototype.hasOwnProperty.call(api, k)) root[k] = api[k];
})(typeof globalThis !== 'undefined' ? globalThis : (typeof window !== 'undefined' ? window : this), function () {
  'use strict';

  var SPRITE_SETS = [
    { set: 'gen5', ext: 'png' },
    { set: 'gen5-shiny', ext: 'png' },
    { set: 'gen5-back', ext: 'png' },
    { set: 'gen5-back-shiny', ext: 'png' },
    { set: 'ani', ext: 'gif' },
    { set: 'ani-shiny', ext: 'gif' },
    { set: 'ani-back', ext: 'gif' },
    { set: 'ani-back-shiny', ext: 'gif' },
    { set: 'dex', ext: 'png' },
    { set: 'dex-shiny', ext: 'png' },
  ];
  var ART_SET = 'zst-mega-art';
  var ART_EXT = 'png';
  var ART_BATTLE_SIZE = 120;
  var TEAMBUILDER_BOX = 96;
  var TEAMBUILDER_X = 10;
  var TEAMBUILDER_Y = 5;
  var BACK = '-back';
  var SHINY = '-shiny';

  function extOf(set) {
    for (var i = 0; i < SPRITE_SETS.length; i++) if (SPRITE_SETS[i].set === set) return SPRITE_SETS[i].ext;
    return set === ART_SET ? ART_EXT : null;
  }

  function spritePath(set, spriteid) {
    return 'sprites/' + set + '/' + spriteid + '.' + extOf(set);
  }

  function localUrl(set, spriteid, meta) {
    return '/' + spritePath(set, spriteid) + '?v=' + meta.v;
  }

  function pick(entry, set, w, h, pixelated) {
    var meta = entry.sets[set];
    if (!meta) return null;
    return { url: localUrl(set, entry.spriteid, meta), w: w || meta.w, h: h || meta.h, pixelated: pixelated };
  }

  function art(entry, size) {
    if (!entry.art) return null;
    var scale = Math.min(1, size / Math.max(entry.art.w, entry.art.h));
    return {
      url: localUrl(ART_SET, entry.spriteid, entry.art),
      w: Math.round(entry.art.w * scale),
      h: Math.round(entry.art.h * scale),
      pixelated: false,
    };
  }

  // Showdown's own order (getSpriteData): its gif when pokedex-mini lists dims for the
  // facing, else the gen-5 png. Where upstream lacks that file the nearest real sprite
  // stands in: any gif of that facing, the plain colouring for a missing shiny, the
  // front for a missing back, then the dex art, and last the Z-A artwork.
  function resolveBattleSprite(entry, opts) {
    var facings = opts.front ? [''] : [BACK, ''];
    var shinies = opts.shiny ? [SHINY, ''] : [''];
    var anim = entry.anim || {};
    for (var f = 0; f < facings.length; f++) {
      var dims = anim[facings[f] ? 'back' : 'front'];
      for (var s = 0; s < shinies.length; s++) {
        var suffix = facings[f] + shinies[s];
        var found = (opts.animated && dims && pick(entry, 'ani' + suffix, dims.w, dims.h, false)) ||
          pick(entry, 'gen5' + suffix, 0, 0, true) ||
          pick(entry, 'ani' + suffix, 0, 0, false);
        if (found) return found;
      }
    }
    return pick(entry, 'dex' + (opts.shiny ? SHINY : ''), 0, 0, false) ||
      pick(entry, 'dex', 0, 0, false) ||
      art(entry, ART_BATTLE_SIZE);
  }

  // Showdown's teambuilder shows a gen-9 mega as its gen-5 png at (10, 5). Anything else
  // is fitted into that same 96px box, centred and standing on its floor.
  function resolveTeambuilderSprite(entry, shiny) {
    var order = shiny ? ['gen5' + SHINY, 'gen5', 'ani' + SHINY, 'ani', 'dex' + SHINY, 'dex'] : ['gen5', 'ani', 'dex'];
    var found = null;
    for (var i = 0; i < order.length && !found; i++) found = pick(entry, order[i], 0, 0, order[i].indexOf('gen5') === 0);
    if (!found) found = art(entry, TEAMBUILDER_BOX);
    if (!found) return null;
    var scale = Math.min(1, TEAMBUILDER_BOX / Math.max(found.w, found.h));
    var w = Math.round(found.w * scale);
    var h = Math.round(found.h * scale);
    return {
      url: found.url,
      w: w,
      h: h,
      x: TEAMBUILDER_X + Math.round((TEAMBUILDER_BOX - w) / 2),
      y: TEAMBUILDER_Y + TEAMBUILDER_BOX - h,
      pixelated: found.pixelated,
    };
  }

  var PNG_SIGNATURE = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
  var PNG_WIDTH_AT = 16;
  var PNG_HEIGHT_AT = 20;
  var GIF_SIGNATURE = 'GIF8';
  var GIF_WIDTH_AT = 6;
  var GIF_HEIGHT_AT = 8;
  var BYTE = 256;

  // Width and height of a PNG or GIF, or null for anything else.
  function imageSize(bytes) {
    var be32 = function (at) { return ((bytes[at] * BYTE + bytes[at + 1]) * BYTE + bytes[at + 2]) * BYTE + bytes[at + 3]; };
    var le16 = function (at) { return bytes[at] + bytes[at + 1] * BYTE; };
    if (bytes.length > PNG_HEIGHT_AT + 3 && PNG_SIGNATURE.every(function (b, i) { return bytes[i] === b; }))
      return { w: be32(PNG_WIDTH_AT), h: be32(PNG_HEIGHT_AT) };
    if (bytes.length > GIF_HEIGHT_AT + 1 && String.fromCharCode(bytes[0], bytes[1], bytes[2], bytes[3]) === GIF_SIGNATURE)
      return { w: le16(GIF_WIDTH_AT), h: le16(GIF_HEIGHT_AT) };
    return null;
  }

  return {
    megaSprites: {
      SPRITE_SETS: SPRITE_SETS,
      ART_SET: ART_SET,
      extOf: extOf,
      spritePath: spritePath,
      resolveBattleSprite: resolveBattleSprite,
      resolveTeambuilderSprite: resolveTeambuilderSprite,
      imageSize: imageSize,
    },
  };
});
