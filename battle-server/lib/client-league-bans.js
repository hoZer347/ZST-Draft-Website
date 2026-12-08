'use strict';

// Hides the league's banned moves and items from the teambuilder's move and item search
// in the ZST formats, and lists the items the league has unbanned. The bans come from
// data/bans.json, synced from the site by lib/tier-sync.js.

// Inlined into the client through toString(): ES5 only, nothing from module scope.
// { variantId: baseId } for the moves the client lists as variants of another (Hidden Power Fire).
function moveAliasesFrom(battleMovedex) {
  var aliases = {};
  for (var id in battleMovedex) {
    var base = battleMovedex[id].realMove || battleMovedex[id].placeholderFor;
    if (base) aliases[id] = ('' + base).toLowerCase().replace(/[^a-z0-9]/g, '');
  }
  return aliases;
}

// Adds the variant ids of every banned base move to the banned move ids.
function expandBans(bans, aliases) {
  var moves = bans.banned.moves.slice();
  for (var variant in aliases) {
    if (bans.banned.moves.indexOf(aliases[variant]) >= 0) moves.push(variant);
  }
  return {
    banned: { moves: moves, items: bans.banned.items },
    unbanned: bans.unbanned
  };
}

// Inlined into the client through toString(): ES5 only, nothing from module scope.
function filterLeagueRows(rows, kind, banned, unbanned) {
  var out = [];
  for (var i = 0; i < rows.length; i++) {
    if (rows[i][0] === kind && banned.indexOf(rows[i][1]) >= 0) continue;
    out.push(rows[i]);
  }
  if (kind !== 'item') return out;
  var start = 0;
  for (var h = 0; h < out.length; h++) {
    if (out[h][0] === 'header' && out[h][1] === 'Items') {
      start = h + 1;
      break;
    }
  }
  for (var u = 0; u < unbanned.length; u++) {
    var id = unbanned[u];
    var present = false;
    for (var p = 0; p < out.length; p++) {
      if (out[p][0] === 'item' && out[p][1] === id) {
        present = true;
        break;
      }
    }
    if (present) continue;
    var at = start;
    while (at < out.length && out[at][0] !== 'header' && out[at][1] < id) at++;
    out.splice(at, 0, ['item', id]);
  }
  return out;
}

// Inlined into the client through toString(): ES5 only, filterLeagueRows passed in.
function installLeagueBans(BattleMoveSearch, BattleItemSearch, bans, filter) {
  var searches = [
    { search: BattleMoveSearch, kind: 'move', banned: bans.banned.moves, unbanned: bans.unbanned.moves },
    { search: BattleItemSearch, kind: 'item', banned: bans.banned.items, unbanned: bans.unbanned.items }
  ];
  for (var i = 0; i < searches.length; i++) {
    var proto = searches[i].search && searches[i].search.prototype;
    if (!proto || typeof proto.getBaseResults !== 'function') return false;
  }
  searches.forEach(function (entry) {
    var proto = entry.search.prototype;
    if (proto.zstLeagueBans) return;
    var original = proto.getBaseResults;
    proto.getBaseResults = function () {
      var rows = original.apply(this, arguments);
      if (('' + this.format).indexOf('zst') < 0) return rows;
      return filter(rows, entry.kind, entry.banned, entry.unbanned);
    };
    proto.zstLeagueBans = true;
  });
  return true;
}

function leagueBansScript(bans) {
  const data = JSON.stringify(bans).replace(/</g, '\\u003c');
  return `<script>
(function () {
  if (!(${installLeagueBans.toString()})(window.BattleMoveSearch, window.BattleItemSearch, ${data}, ${filterLeagueRows.toString()}))
    console.error('[zst] BattleMoveSearch or BattleItemSearch is missing: the league move and item bans are not applied in the teambuilder.');
})();
</script>`;
}

module.exports = { moveAliasesFrom, expandBans, filterLeagueRows, installLeagueBans, leagueBansScript };
