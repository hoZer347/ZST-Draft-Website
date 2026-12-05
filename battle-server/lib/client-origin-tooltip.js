'use strict';

// Puts "<trainer> S<season> W<week>" from their |request| in italics under the name on the player's own Random ZST mon tooltips.

// Inlined into the client through toString(): ES5 only, nothing from module scope.
// A mon not yet sent out has no ident, so it matches by details; a side never repeats a species.
function originFor(battle, clientPokemon, serverPokemon) {
  if (serverPokemon) return serverPokemon.zstOrigin || '';
  var mine = battle && battle.myPokemon;
  if (!clientPokemon || !mine || clientPokemon.side !== battle.mySide) return '';
  for (var i = 0; i < mine.length; i++) {
    var same = clientPokemon.ident
      ? mine[i].ident === clientPokemon.ident
      : clientPokemon.checkDetails(mine[i].details);
    if (same) return mine[i].zstOrigin || '';
  }
  return '';
}

// Inlined into the client through toString(): ES5 only, originFor passed in.
function installOriginTooltip(BattleTooltips, BattleLog, findOrigin) {
  var proto = BattleTooltips && BattleTooltips.prototype;
  if (proto && proto.zstOriginTooltip) return true;
  if (!proto || typeof proto.showPokemonTooltip !== 'function') return false;
  var show = proto.showPokemonTooltip;
  proto.showPokemonTooltip = function (clientPokemon, serverPokemon) {
    var text = show.apply(this, arguments);
    var origin = findOrigin(this.battle, clientPokemon, serverPokemon);
    var header = text.indexOf('<h2>');
    var nameEnd = header < 0 ? -1 : text.indexOf('<br />', header);
    if (!origin || nameEnd < 0) return text;
    return text.slice(0, nameEnd) + '<br /><small><em>' + BattleLog.escapeHTML(origin) + '</em></small>' + text.slice(nameEnd);
  };
  proto.zstOriginTooltip = true;
  return true;
}

const ORIGIN_TOOLTIP = `<script>
(function () {
  if (!(${installOriginTooltip.toString()})(window.BattleTooltips, window.BattleLog, ${originFor.toString()}))
    console.error('[zst] BattleTooltips.showPokemonTooltip is missing: Random ZST tooltips show no trainer, season or week.');
})();
</script>`;

module.exports = { originFor, installOriginTooltip, ORIGIN_TOOLTIP };
