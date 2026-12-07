using DraftLeague.Web.Models;

namespace DraftLeague.Web.Services;

/// <summary>
/// Parses one Showdown battle log into per-mon stats for that game: kills,
/// deaths, damage dealt/taken (cumulative % of a full HP bar), self-heal,
/// ally-heal, and crits. Everything is attributed by battle slot (p1a…p2b) and
/// resolved to a drafted <see cref="Pick"/> via the supplied resolver.
///
/// Indirect damage counts too, credited to its source: entry hazards (Stealth
/// Rock, Spikes, Toxic Spikes, G-Max Steelsurge) to whoever set them, status
/// chip (poison/burn) to whoever inflicted it, damaging weather (Sandstorm/Hail)
/// to whoever set it, a Perish Song counter to whoever cast it, and contact/bind
/// effects (Rocky Helmet, Rough Skin, Leech Seed) to the [of] mon, and a faint
/// from any of these is a kill for that source, even after it has left the field.
/// A delayed attack (Future Sight, Doom Desire) is its user's direct damage and
/// KO, however long ago it was used.
///
/// HP in the log is a fraction, own side shows real HP (200/281), the opponent
/// shows a percent (88/100), so working in "% of max" keeps both consistent.
///
/// A mon disguised by Illusion is credited as itself from the moment it enters:
/// <see cref="IllusionResolver"/> names the real mon behind each switch-in.
/// </summary>
public static class ReplayStatsScraper
{
    public sealed class GameStat
    {
        public int Kills, Deaths, Crits, ActiveTurns;
        // Led the battle: was one of the initial active mons (switched in before
        // turn 1). Set on the resolved Pick, so a mon that mega-evolves later in
        // the game keeps its starter flag; the mega occupies the same slot and
        // resolves to the same Pick, so it is never re-counted as a fresh switch-in.
        public bool Started;
        // The first turn this mon was on the field: 1 for a lead, N for a mon sent in
        // during turn N or as a replacement at the end of turn N - 1. 0 when it was
        // brought but never entered.
        public int StartTurn;
        // Terastallized at some point this game. Lets the UI grey a mon's Tera type
        // when it was never actually used.
        public bool Terastallized;
        // Finished the battle: was still on the field and NOT fainted when the game
        // ended (|win| / |tie|). The winning side's standing mons; a mon KO'd or
        // benched at the end doesn't count.
        public bool Finished;
        // Damage is split by source (direct = a mon's own move landing; indirect =
        // everything else it caused/suffered, hazards, status chip, weather, Rocky
        // Helmet, Leech Seed, recoil, Life Orb) and, for damage dealt / healing
        // given, by target side. Dealt*/Healed count opponents / allies (the useful
        // default); the Ally/Enemy buckets hold friendly-fire damage and enemy
        // healing separately, so the UI can fold them in only when asked.
        public double DealtDirect, DealtIndirect, TakenDirect, TakenIndirect, Recovered, Healed;
        public double DealtAllyDirect, DealtAllyIndirect, HealedEnemy;
        // Healing a mon caused for someone else WITHOUT a heal move: it hit an absorb
        // ability (Volt Absorb, Water Absorb, Earth Eater, Dry Skin), which healed the
        // struck mon. Credited to the mon whose move triggered it, split ally / enemy.
        public double HealedAllyIndirect, HealedEnemyIndirect;
        // Allies knocked out: a mon that KO'd its own teammate (e.g. by handing it a
        // damaging item that finished it, or friendly fire). Kept apart from Kills.
        public int AlliesKoed;
        // Self-KOs: this mon took ITSELF down, no enemy or ally credited (Explosion /
        // Final Gambit, self-damage that finished it, or a faint whose source we don't
        // yet attribute). So every faint is exactly one of Kills+AlliesKoed+SelfKos.
        public int SelfKos;
        // Self-inflicted damage (recoil, Life Orb, own Toxic/Flame Orb, confusion,
        // crash, HP-cost moves) is kept out of Taken, it's a mon hurting itself.
        public double TakenSelf;
        public double Dealt => DealtDirect + DealtIndirect;
        public double Taken => TakenDirect + TakenIndirect;
    }

    /// <summary>Per-mon stats for one game, its total turn count, and a tally of any
    /// indirect damage that couldn't be credited to a dealer, keyed by [from] source
    /// (an audit aid: a healthy game leaves this empty).</summary>
    public sealed record Result(Dictionary<Pick, GameStat> Stats, int Turns, Dictionary<string, double> Uncredited);

    private sealed class SlotState
    {
        public Pick? Pick;
        public double Hp = 1;
    }

    // The four active battle slots in doubles (singles just never fill p1b/p2b).
    private static readonly string[] ActiveSlots = ["p1a", "p1b", "p2a", "p2b"];

    /// <param name="resolve">(side "p1"/"p2", raw species) → the drafted Pick, or null.</param>
    public static Result Scrape(string log, Func<string, string, Pick?> resolve)
    {
        var stats = new Dictionary<Pick, GameStat>();
        GameStat Stat(Pick p) => stats.TryGetValue(p, out var g) ? g : stats[p] = new GameStat();
        var uncredited = new Dictionary<string, double>();

        var slots = new Dictionary<string, SlotState>();
        SlotState Slot(string id) => slots.TryGetValue(id, out var s) ? s : slots[id] = new SlotState();

        // The mon currently occupying a slot, or null. Used to resolve a source
        // slot to the Pick to credit.
        Pick? PickAt(string? id) => id is not null && slots.TryGetValue(id, out var s) ? s.Pick : null;

        // Swap two slot keys in a per-slot map (for Ally Switch), preserving the
        // "missing" state so a slot that had no entry doesn't gain a stale one.
        static void SwapKeys<T>(Dictionary<string, T> d, string a, string b)
        {
            var hasA = d.TryGetValue(a, out var va);
            var hasB = d.TryGetValue(b, out var vb);
            if (hasB) d[a] = vb!; else d.Remove(a);
            if (hasA) d[b] = va!; else d.Remove(b);
        }

        string? attacker = null;                            // slot of the move currently resolving
        var lastMove = new Dictionary<string, string>();    // slot → move id it last used (to spot self-KO moves on faint)
        var lastKiller = new Dictionary<string, (Pick pick, bool ally)>(); // victim slot → last damager + whether it was a same-side (ally) hit
        Pick? bondKiller = null;                            // a Destiny Bond just fired → credit the NEXT faint (its killer, dragged down) to this mon
        var bindOwner = new Dictionary<string, Pick>();     // partially-trapped slot → who trapped it (their bind chip carries no [of])
        var residualSource = new Dictionary<string, Pick>(); // cursed/salt-cured/nightmared slot → who applied it (their per-turn chip carries no [of])
        var itemGiver = new Dictionary<Pick, (Pick pick, string side)>(); // mon holding a GIVEN damaging item → who handed it over via Trick/Switcheroo/Bestow (and their side); so a tricked Life Orb / Sticky Barb chip is credited to the giver, not the holder. Mon-keyed so it survives switches
        var confusionSource = new Dictionary<Pick, (Pick pick, string side)>(); // confused mon → who confused it (and their side); ABSENT = self-inflicted (Thrash/Outrage/Petal Dance fatigue), so its self-hit stays self-damage
        var enteredThisTurn = new HashSet<string>();        // slots whose occupant just switched in and hasn't acted; a bare tox here is Toxic Spikes poisoning it, not a Toxic move
        var statusSource = new Dictionary<Pick, Pick>();    // afflicted mon → who inflicted its major status (mon-keyed: burn/poison persists across switches, unlike a slot)
        var statusSelf = new HashSet<Pick>();               // mons whose status is self-inflicted (Toxic/Flame Orb)
        var hazardOwner = new Dictionary<string, Pick>();   // "side:hazardid" → who set the hazard
        (Pick pick, string side)? grassyTerrain = null;     // who set Grassy Terrain, and their side
        (Pick pick, string side)? weather = null;           // who set the current damaging weather, and their side
        string? weatherKind = null;                          // the active weather's id, to tell a genuine set from a bare re-announce
        var perishOwner = new Dictionary<string, (Pick pick, string side)>(); // slot with a perish counter → who cast it (and their side)
        string? moveTarget = null;                          // target slot of the move currently resolving
        var futureOwner = new Dictionary<string, (Pick? pick, string side)>(); // slot a Future Sight / Doom Desire is aimed at → its user (and side). Showdown keeps it as a slot condition, so it survives switches
        (string slot, Pick? pick, string side)? futureHit = null; // a future attack landing now: its bare -damage/-crit on that slot belong to its user, not the stale mover
        var turns = 0;
        // The turn a mon entering now is first on the field for: a lead or a switch
        // during turn N is there for N, a replacement after the |upkeep| that ends
        // turn N is first there for N + 1.
        var entryTurn = 1;

        var lines = log.Split('\n');
        var disguised = IllusionResolver.DisguisedEntries(lines);

        for (var lineAt = 0; lineAt < lines.Length; lineAt++)
        {
            var line = lines[lineAt].TrimEnd('\r');
            if (line.Length == 0 || line[0] != '|') continue;
            var parts = line.Split('|');
            var cmd = parts.Length > 1 ? parts[1] : "";

            switch (cmd)
            {
                case "replace":
                {
                    // An Illusion breaking: the mon was here all along (and already credited
                    // as itself), so only its name changes. No HP comes with the line.
                    if (parts.Length < 4) break;
                    var revealed = Slot(SlotId(parts[2]));
                    revealed.Pick = resolve(SideOf(parts[2]), parts[3].Split(',')[0].Trim());
                    if (revealed.Pick is not null) Stat(revealed.Pick);
                    break;
                }

                case "switch":
                case "drag":
                {
                    if (parts.Length < 4) break;
                    var sid = SlotId(parts[2]);
                    var slot = Slot(sid);
                    slot.Pick = resolve(sid[..2], disguised.TryGetValue(lineAt, out var real) ? real : parts[3].Split(',')[0].Trim());
                    slot.Hp = parts.Length > 4 ? ParseHp(parts[4]) : 1;
                    if (slot.Pick is not null)
                    {
                        var entrant = Stat(slot.Pick); // switching in counts as "brought" (GP)
                        // The leads switch in before turn 1; mark them as starters.
                        // A forced switch (drag) only happens mid-game.
                        if (cmd == "switch" && turns == 0) entrant.Started = true;
                        if (entrant.StartTurn == 0) entrant.StartTurn = entryTurn;
                    }
                    lastKiller.Remove(sid);
                    enteredThisTurn.Add(sid); // a bare tox on this mon before it acts is Toxic Spikes, not a move
                    // statusSource/statusSelf are mon-keyed and intentionally NOT cleared here:
                    // a major status rides along to the bench and resumes on switch-in.
                    bindOwner.Remove(sid); // the trap breaks when the mon leaves
                    residualSource.Remove(sid); // curse/salt cure end when the mon leaves
                    perishOwner.Remove(sid); // its perish counter clears on switch-out
                    break;
                }

                case "swap":
                {
                    // Ally Switch trades the two active mons on a side (…a ↔ …b).
                    // Every per-slot fact about the occupant must follow it to its new slot, or
                    // damage/heal after the switch is credited to the wrong Pick.
                    if (parts.Length < 3) break;
                    var side = SideOf(SlotId(parts[2]));
                    string slotA = side + "a", slotB = side + "b";
                    SwapKeys(slots, slotA, slotB);
                    SwapKeys(lastKiller, slotA, slotB);
                    SwapKeys(bindOwner, slotA, slotB);
                    SwapKeys(residualSource, slotA, slotB);
                    SwapKeys(perishOwner, slotA, slotB);
                    // statusSource/statusSelf are mon-keyed, so Ally Switch needs no fixup.
                    // futureOwner stays: Showdown's slot condition doesn't move with Ally Switch.
                    break;
                }

                case "poke":
                    // Team preview lists all six brought mons, count each as
                    // played (GP), even one that never comes off the bench.
                    if (parts.Length > 3)
                    {
                        var brought = resolve(parts[2], parts[3].Split(',')[0].Trim());
                        if (brought is not null) Stat(brought);
                    }
                    break;

                case "turn":
                    // One turn elapsed; whoever is on the field this turn is
                    // "present" for it. Two slots per side, so a mon that never
                    // leaves gets one presence-turn per game turn. A fainted mon
                    // whose slot has no replacement (Hp 0) is NOT present: without the
                    // Hp guard it would keep counting to the end of the game.
                    turns++;
                    entryTurn = turns;
                    enteredThisTurn.Clear(); // switch-in state only spans a switch → its immediate hazard chip
                    foreach (var sid in ActiveSlots)
                        if (slots.TryGetValue(sid, out var occ) && occ.Pick is not null && occ.Hp > 0)
                            Stat(occ.Pick).ActiveTurns++;
                    break;

                case "upkeep":
                    entryTurn = turns + 1;
                    break;

                case "move":
                    attacker = parts.Length > 2 ? SlotId(parts[2]) : null;
                    if (attacker is not null && parts.Length > 3) lastMove[attacker] = ToId(parts[3]);
                    moveTarget = parts.Length > 4 && parts[4].Length > 0 ? SlotId(parts[4]) : null;
                    futureHit = null;
                    break;

                case "-crit":
                    if (futureHit is { } fc && parts.Length > 2 && fc.slot == SlotId(parts[2]))
                    {
                        if (fc.pick is not null) Stat(fc.pick).Crits++;
                    }
                    else if (attacker is not null && slots.TryGetValue(attacker, out var a) && a.Pick is not null)
                        Stat(a.Pick).Crits++;
                    break;

                case "-terastallize":
                    // |-terastallize|p1a: Name|Type: the mon in that slot used its Tera.
                    if (parts.Length > 2 && PickAt(SlotId(parts[2])) is { } tera)
                        Stat(tera).Terastallized = true;
                    break;

                case "-status":
                {
                    // Classify where a status came from, so its residual chip (and any
                    // KO it leads to) is credited to the opponent that inflicted it, or
                    // marked self-inflicted when it's the mon's own Toxic/Flame Orb.
                    if (parts.Length < 3) break;
                    var victimSlot = SlotId(parts[2]);
                    var victim = Slot(victimSlot).Pick;
                    if (victim is null) break;
                    var (skind, sname, sof) = Tags(parts);
                    var statusId = parts.Length > 3 ? ToId(parts[3]) : "";
                    statusSource.Remove(victim);
                    statusSelf.Remove(victim);
                    if (sname is null && sof is null && statusId is "psn" or "tox"
                        && enteredThisTurn.Contains(victimSlot)
                        && hazardOwner.GetValueOrDefault(HazardKey(SideOf(victimSlot), "Toxic Spikes")) is { } tsOwner)
                    {
                        // Poisoned on switch-in by Toxic Spikes. Real logs emit a BARE tox
                        // here (no [from]), which looks identical to a Toxic move, so tell
                        // them apart by "did this mon just switch in": on switch-in with
                        // Toxic Spikes down, credit the layer, not the last mon that moved.
                        statusSource[victim] = tsOwner;
                    }
                    else if (sname is null && attacker is not null)
                    {
                        // Bare -status → the mon that just moved inflicted it.
                        var inflictor = PickAt(attacker);
                        if (inflictor is not null) statusSource[victim] = inflictor;
                    }
                    else if (sname is not null && ToId(sname) == "toxicspikes")
                    {
                        // Older/synthetic logs tag the switch-in poison |[from] move: Toxic
                        // Spikes; credit its setter the same way.
                        var owner = hazardOwner.GetValueOrDefault(HazardKey(SideOf(victimSlot), "Toxic Spikes"));
                        if (owner is not null) statusSource[victim] = owner;
                    }
                    else if (sof is not null)
                    {
                        // An opponent's contact ability (Flame Body, Poison Point,
                        // Effect Spore), the [of] mon inflicted it.
                        var inflictor = PickAt(sof);
                        if (inflictor is not null) statusSource[victim] = inflictor;
                    }
                    else if (skind is "item" or "ability")
                    {
                        // Own Toxic Orb / Flame Orb (no [of]), self-inflicted, so its
                        // chip is the mon's own doing.
                        statusSelf.Add(victim);
                    }
                    break;
                }

                case "-item":
                {
                    // A mon received an item via Trick / Switcheroo / Bestow. If it's a
                    // damaging item (Life Orb, Sticky Barb), the giver, not the holder,
                    // owns its self-chip: remember who handed it over so that chip (and any
                    // KO) is credited to them. Frisk/other reveals carry an ability [from]
                    // and are ignored. (Other |-item| reveals without a transfer move do
                    // not set a giver.)
                    if (parts.Length < 4) break;
                    var (ikind, iname, iof) = Tags(parts);
                    if (ikind == "move" && ToId(iname ?? "") is "trick" or "switcheroo" or "bestow"
                        && iof is { } giverSlot && Slot(SlotId(parts[2])).Pick is { } receiver
                        && PickAt(giverSlot) is { } giver && !ReferenceEquals(giver, receiver))
                        itemGiver[receiver] = (giver, SideOf(giverSlot));
                    break;
                }

                case "-sidestart":
                {
                    // A hazard just went down. The setter is whoever just moved;
                    // remember them so the chip it does on switch-ins is credited.
                    if (parts.Length < 4 || attacker is null) break;
                    var owner = PickAt(attacker);
                    if (owner is not null) hazardOwner[HazardKey(SideOf(parts[2]), CondName(parts[3]))] = owner;
                    break;
                }

                case "-sideend":
                    // Hazard cleared (Rapid Spin, Defog…), drop its owner so a
                    // re-set later can't inherit stale credit.
                    if (parts.Length >= 4) hazardOwner.Remove(HazardKey(SideOf(parts[2]), CondName(parts[3])));
                    break;

                case "-fieldstart":
                {
                    // Grassy Terrain, set by the move (attacker) or Grassy Surge on
                    // switch-in (the [of] mon). Remember the setter and their side so
                    // the HP it heals their allies with is credited to them.
                    if (parts.Length < 3 || ToId(CondName(parts[2])) != "grassyterrain") break;
                    var setter = Tags(parts).ofSlot ?? attacker;
                    var owner = PickAt(setter);
                    if (owner is not null && setter is not null) grassyTerrain = (owner, SideOf(setter));
                    break;
                }

                case "-fieldend":
                    if (parts.Length >= 3 && ToId(CondName(parts[2])) == "grassyterrain") grassyTerrain = null;
                    break;

                case "-weather":
                {
                    // Sandstorm/Hail chip each turn is credited to whoever set the
                    // weather. A fresh set names its setter: a move (|-weather|Sandstorm|,
                    // setter = the mon that just moved) or an ability (|-weather|Sandstorm|
                    // [from] ability: Sand Stream|[of] p1a: Tyranitar). |[upkeep]| just
                    // ticks the existing weather (keep the owner); |none| clears it.
                    if (parts.Length < 3) break;
                    var kind = ToId(parts[2]);
                    if (kind == "none") { weather = null; weatherKind = null; break; }
                    var upkeep = false;
                    for (var i = 3; i < parts.Length; i++)
                        if (parts[i].Trim() == "[upkeep]") { upkeep = true; break; }
                    if (upkeep) break;
                    // A bare re-announce of the SAME weather (no [of]) is not a new setter,
                    // just the engine repeating the field state: keep the current owner, or
                    // its stale last-mover would wrongly own (and self-take) the chip.
                    var wof = Tags(parts).ofSlot;
                    if (wof is null && kind == weatherKind && weather is not null) break;
                    var setter = wof ?? attacker;
                    var wOwner = PickAt(setter);
                    weather = wOwner is not null && setter is not null ? (wOwner, SideOf(setter)) : null;
                    weatherKind = kind;
                    break;
                }

                case "-start":
                {
                    // Perish Song / Perish Body counter. The initial |-start|slot|perish3|
                    // names no source, but it is emitted right after the Perish Song move
                    // (or Perish Body contact) with the mover still set as `attacker`, so
                    // the current mover owns it. When the counter reaches |perish0| the mon
                    // faints this turn with no -damage of its own, so arm the KO here
                    // (cross-side only: a Perish Song that fells the caster's own ally, or
                    // the caster itself, is friendly fire / self, not a kill).
                    if (parts.Length < 4) break;
                    var pslot = SlotId(parts[2]);
                    var pname = ToId(parts[3]);
                    if (IsFutureMove(parts[3]))
                    {
                        // |-start|user|move: Future Sight| names only the user; the slot it
                        // will hit is the target on the |move| line just before.
                        if (moveTarget is not null) futureOwner[moveTarget] = (PickAt(pslot), SideOf(pslot));
                    }
                    else if (pname == "perish3")
                    {
                        var pOwner = PickAt(attacker);
                        if (pOwner is not null && attacker is not null) perishOwner[pslot] = (pOwner, SideOf(attacker));
                    }
                    else if (pname == "perish0" && perishOwner.TryGetValue(pslot, out var po)
                             && po.side != SideOf(pslot) && !ReferenceEquals(po.pick, PickAt(pslot)))
                    {
                        lastKiller[pslot] = (po.pick, false); // Perish only arms cross-side, so an enemy KO
                    }
                    else if (pname is "curse" or "saltcure" or "nightmare")
                    {
                        // Ghost Curse / Salt Cure / Nightmare lay a per-turn residual on the
                        // target. Curse names its caster in [of]; Salt Cure / Nightmare are
                        // applied by the mon that just moved. Remember them so each turn's
                        // chip is credited to that mon (dealt indirect), not left orphaned.
                        var src = Tags(parts).ofSlot is { } os ? PickAt(os) : PickAt(attacker);
                        if (src is not null) residualSource[pslot] = src;
                    }
                    else if (pname == "confusion" && PickAt(pslot) is { } confused)
                    {
                        // Who confused this mon decides where its self-hit lands. Fatigue
                        // confusion (Thrash/Outrage/Petal Dance ending) is self-inflicted,
                        // so leave no source and the hit stays self-damage. Otherwise the
                        // mon that just moved (Confuse Ray, or Teeter Dance from an ally,
                        // named in [of] when present) owns the hit and any KO it leads to.
                        confusionSource.Remove(confused);
                        var fatigue = false;
                        for (var i = 4; i < parts.Length; i++)
                            if (parts[i].Trim() == "[fatigue]") { fatigue = true; break; }
                        var cof = Tags(parts).ofSlot ?? attacker;
                        if (!fatigue && cof is not null && PickAt(cof) is { } confuser)
                            confusionSource[confused] = (confuser, SideOf(cof));
                    }
                    break;
                }

                case "-damage":
                {
                    if (parts.Length < 4) break;
                    var sid = SlotId(parts[2]);
                    var slot = Slot(sid);
                    var delta = (slot.Hp - ParseHp(parts[3])) * 100;
                    slot.Hp = ParseHp(parts[3]);
                    if (delta <= 0) break;

                    var (kind, from, ofSlot) = Tags(parts);
                    // Classify the source. Direct = a move landing (no [from]). Self =
                    // the mon hurting itself (recoil, Life Orb, own Toxic/Flame Orb,
                    // confusion, or a move's HP cost / crash that lands on the user).
                    // Otherwise indirect, credited to: an entry hazard's setter (even
                    // after they've left); the status inflictor; or the [of] mon of a
                    // contact/bind effect (Rocky Helmet, Rough Skin, Leech Seed).
                    // dealerSlot is kept only where the source is on the field, to
                    // tell ally from enemy.
                    var direct = from is null;
                    Pick? dealer; string? dealerSlot; bool self;
                    if (direct && futureHit is { } fh && fh.slot == sid)
                    {
                        // A future attack's hit, credited to its user even if it has since
                        // left the field. The side sentinel keeps an ally-targeted one friendly fire.
                        dealer = fh.pick; dealerSlot = fh.side + "a";
                        self = ReferenceEquals(dealer, slot.Pick);
                        futureHit = null;
                    }
                    else if (direct)
                    {
                        dealer = PickAt(attacker); dealerSlot = attacker;
                        self = ReferenceEquals(dealer, slot.Pick); // a move's HP cost / crash on the user
                    }
                    else if (IsSelfSource(from!))
                    {
                        // Recoil / Struggle / crash / own damaging item / confusion are
                        // self-damage by default. Two exceptions the game pins on another
                        // mon: confusion inflicted by an opponent or ally (tracked at
                        // |-start|confusion), and a damaging item TRICKED on by another mon
                        // (tracked at |-item|). Those book to that mon, ally or enemy.
                        (Pick pick, string side)? ext = null;
                        if (slot.Pick is not null)
                        {
                            if (ToId(from!) == "confusion" && confusionSource.TryGetValue(slot.Pick, out var cs)) ext = cs;
                            else if (kind == "item" && itemGiver.TryGetValue(slot.Pick, out var ig)) ext = ig;
                        }
                        if (ext is { } e) { dealer = e.pick; dealerSlot = e.side + "a"; self = false; }
                        else { dealer = null; dealerSlot = null; self = true; }
                    }
                    // The holder's own item / ability / form hurting itself carries no
                    // [of] (Solar Power, Dry Skin in sun, Mimikyu's disguise break, and
                    // any self-item chip): an [of] would name an OPPONENT'S effect. So an
                    // item/ability/pokemon source with no [of] is self.
                    else if ((kind is "item" or "ability" or "pokemon") && ofSlot is null) { dealer = null; dealerSlot = null; self = true; }
                    else if (IsHazard(from!)) { dealer = hazardOwner.GetValueOrDefault(HazardKey(SideOf(sid), from!)); dealerSlot = null; self = false; }
                    else if (from is "psn" or "brn")
                    {
                        if (slot.Pick is not null && statusSource.TryGetValue(slot.Pick, out var inflictor)) { dealer = inflictor; dealerSlot = null; self = false; }
                        else { dealer = null; dealerSlot = null; self = slot.Pick is not null && statusSelf.Contains(slot.Pick); } // own Toxic/Flame Orb
                    }
                    else if (IsWeather(from!))
                    {
                        // Weather chips every non-immune mon on the field, so unlike a
                        // hazard it can hit the setter's own ally: tag the source with the
                        // setter's side (a sentinel slot) so friendly weather damage lands
                        // in the ally bucket and never scores a kill.
                        dealer = weather?.pick;
                        dealerSlot = weather is { } w ? w.side + "a" : null;
                        self = false;
                    }
                    else if (IsResidual(from!)) { dealer = residualSource.GetValueOrDefault(sid); dealerSlot = null; self = false; }
                    else if (IsBindMove(ToId(from!))) { dealer = bindOwner.GetValueOrDefault(sid); dealerSlot = null; self = false; }
                    // An [of]-tagged effect: usually an opponent's (Rocky Helmet, Rough
                    // Skin, Aftermath…), but some name the holder itself (Solar Power /
                    // Dry Skin tag [of] the sufferer), which is self-damage.
                    else { dealer = PickAt(ofSlot); dealerSlot = ofSlot; self = ReferenceEquals(dealer, slot.Pick); }

                    // A resolved source that IS the victim is the mon's own effect hurting
                    // itself (e.g. the weather it set): self-damage, never taken-from-another.
                    // This keeps dealt-to-others == taken-from-others (a dealer that is the
                    // victim would otherwise book taken with no matching dealt and no flag).
                    if (!self && ReferenceEquals(dealer, slot.Pick)) { self = true; dealer = null; dealerSlot = null; }

                    if (slot.Pick is not null)
                    {
                        var v = Stat(slot.Pick);
                        if (self)
                        {
                            v.TakenSelf += delta;
                            // The mon's own damage is now the most recent hit to its slot,
                            // so a faint with no new attacker is a self-KO, not a kill for
                            // whatever enemy last touched it (recoil/Struggle/confusion/own
                            // orb). A real later enemy hit re-arms lastKiller below.
                            lastKiller.Remove(sid);
                        }
                        else if (direct) v.TakenDirect += delta;
                        else v.TakenIndirect += delta;
                    }
                    if (!self && dealer is not null && !ReferenceEquals(dealer, slot.Pick))
                    {
                        // Friendly fire (a spread move hitting your own ally) is kept
                        // apart so it never inflates damage-to-opponents, and never
                        // scores a kill.
                        var ally = dealerSlot is not null && SameSide(dealerSlot, sid);
                        var d = Stat(dealer);
                        if (ally)
                        {
                            if (direct) d.DealtAllyDirect += delta; else d.DealtAllyIndirect += delta;
                        }
                        else
                        {
                            if (direct) d.DealtDirect += delta; else d.DealtIndirect += delta;
                        }
                        lastKiller[sid] = (dealer, ally); // last damager + ally-ness; the faint credits Kills vs AlliesKoed
                    }
                    else if (!self && dealer is null)
                    {
                        // Damage with no dealer credited (audit tally): keyed by [from], or
                        // "(direct)" for a bare hit whose attacker slot didn't resolve.
                        var key = from ?? "(direct)";
                        uncredited[key] = uncredited.GetValueOrDefault(key) + delta;
                    }
                    break;
                }

                case "-activate":
                {
                    if (parts.Length < 4) break;
                    var actSlot = SlotId(parts[2]);
                    var effect = parts[3];
                    // Destiny Bond triggering: the mon that just KO'd this slot's
                    // occupant is taken down with it, and that killer faints with NO
                    // -damage of its own (so lastKiller can't credit it). Showdown emits
                    // the Destiny Bond user's own faint, then this activate, then the
                    // killer's faint, so remember the DB user and credit the very next
                    // faint to it.
                    if (ToId(effect).Contains("destinybond")) { bondKiller = PickAt(actSlot); break; }
                    // Partial-trap set/refresh: |-activate|victim|move: Whirlpool|[of]
                    // binder. The per-turn bind chip that follows carries no [of], so
                    // remember the trapper here to credit its damage (and any KO).
                    if (effect.StartsWith("move:") && IsBindMove(ToId(effect["move:".Length..]))
                        && Tags(parts).ofSlot is { } of && PickAt(of) is { } binder)
                        bindOwner[actSlot] = binder;
                    break;
                }

                case "-heal":
                {
                    if (parts.Length < 4) break;
                    var sid = SlotId(parts[2]);
                    var slot = Slot(sid);
                    var heal = (ParseHp(parts[3]) - slot.Hp) * 100;
                    slot.Hp = ParseHp(parts[3]);
                    if (heal <= 0) break;

                    var (kind, name, ofSlot) = Tags(parts);
                    var silent = false;
                    for (var i = 4; i < parts.Length; i++)
                        if (parts[i].Trim() == "[silent]") { silent = true; break; }

                    // Who to credit. Grassy Terrain (from the move or Grassy Surge)
                    // heals every grounded mon each turn: the HP it restores to the
                    // setter's teammates is ally-healing credited to the setter, while
                    // its own tick and the opponents' are self-recovery. Otherwise:
                    // Showdown emits a BARE |-heal| (no [from]/[of]) for a move's
                    // healing, including the ally half of Life Dew / Lunar Blessing /
                    // Pollen Puff / Heal Pulse, so a tag-less heal on someone other
                    // than the mon that just moved is that mover healing an ally; a
                    // tag-less heal on the mover itself (Recover, Roost) is self.
                    // Anything with a [from] is a self source (Leftovers, Regenerator,
                    // Aqua Ring, Wish…) except drain, whose [of] is the victim not a
                    // healer. [silent] heals (Leech Seed, Rest) fire at end of turn
                    // with a stale attacker, so are never credited to it.
                    // An ABSORB ability (Water/Volt Absorb, Earth Eater, Dry Skin)
                    // heals its own holder when struck by the matching move type: its
                    // [of] is the ATTACKER whose move triggered it, NOT a healer, so
                    // like drain the HP is self-recovery. (Only these; an ally-healing
                    // ability such as Hospitality instead puts the healer in [of], so
                    // it must fall through to the [of] branch, not self.)
                    // Resolve the healer and their side. Healing someone other than
                    // the healer is credited as ally-healing (same side) or enemy-
                    // healing (Heal Pulse on a foe, your Grassy Terrain topping them
                    // up); a healerSide of null means it resolved to self-recovery.
                    Pick? healerPick; string? healerSide;
                    if (name is not null && ToId(name) == "grassyterrain" && grassyTerrain is not null && !ReferenceEquals(grassyTerrain.Value.pick, slot.Pick))
                    {
                        healerPick = grassyTerrain.Value.pick; healerSide = grassyTerrain.Value.side;
                    }
                    else if (silent || name == "drain" || (kind == "ability" && IsAbsorbHealAbility(name)))
                    {
                        healerPick = slot.Pick; healerSide = null; // drain / absorb-ability heal / Leech Seed / Rest → self
                    }
                    else if (ofSlot is not null)
                    {
                        healerPick = PickAt(ofSlot); healerSide = ofSlot is null ? null : SideOf(ofSlot);
                    }
                    else if (name is null && attacker is not null && attacker != sid)
                    {
                        healerPick = PickAt(attacker); healerSide = SideOf(attacker); // a move healing someone else
                    }
                    else
                    {
                        healerPick = slot.Pick; healerSide = null; // Recover, Leftovers, Regenerator, Wish… → self
                    }

                    if (healerPick is not null && healerSide is not null && !ReferenceEquals(healerPick, slot.Pick))
                    {
                        var s = Stat(healerPick);
                        if (healerSide == SideOf(sid)) s.Healed += heal; else s.HealedEnemy += heal;
                    }
                    else if (slot.Pick is not null)
                    {
                        Stat(slot.Pick).Recovered += heal;
                    }
                    break;
                }

                case "-end":
                    // |-end|target|move: Future Sight| announces the delayed hit; the bare
                    // -damage (and any -crit) that follows is it, not the last mover's move.
                    if (parts.Length > 3 && IsFutureMove(parts[3]) && futureOwner.Remove(SlotId(parts[2]), out var fo))
                        futureHit = (SlotId(parts[2]), fo.pick, fo.side);
                    break;

                case "-sethp":
                    if (parts.Length > 3) Slot(SlotId(parts[2])).Hp = ParseHp(parts[3]);
                    break;

                case "faint":
                {
                    if (parts.Length < 3) break;
                    var sid = SlotId(parts[2]);
                    var slot = Slot(sid);
                    // Book the HP of a faint that carries NO -damage line of its own,
                    // told apart from a normal KO by HP still > 0 (a damaging hit would
                    // have set it to 0 first):
                    //  - a self-KO move (Explosion family, Final Gambit, the sacrifices)
                    //    is self-damage;
                    //  - Perish Song fells the mon from its counter, credited to whoever
                    //    set the song as indirect damage (self if it felled itself, ally
                    //    or enemy otherwise).
                    var selfKo = slot.Hp > 0 && SelfKoMoves.Contains(lastMove.GetValueOrDefault(sid, ""));
                    (Pick pick, string side)? perishPo = null;
                    if (!selfKo && slot.Hp > 0 && perishOwner.TryGetValue(sid, out var po)) perishPo = po;
                    if (slot.Pick is not null && slot.Hp > 0)
                    {
                        var dmg = slot.Hp * 100;
                        if (selfKo) Stat(slot.Pick).TakenSelf += dmg;
                        else if (perishPo is { } pp)
                        {
                            if (ReferenceEquals(pp.pick, slot.Pick)) Stat(slot.Pick).TakenSelf += dmg;
                            else
                            {
                                Stat(slot.Pick).TakenIndirect += dmg;
                                var ally = pp.side == SideOf(sid);
                                if (ally) { Stat(pp.pick).DealtAllyIndirect += dmg; lastKiller[sid] = (pp.pick, true); }
                                else Stat(pp.pick).DealtIndirect += dmg; // its KO was armed at perish0
                            }
                        }
                    }
                    slot.Hp = 0;
                    if (slot.Pick is not null) Stat(slot.Pick).Deaths++;
                    // A Destiny Bond drag-down takes precedence: that killer faints with
                    // no -damage of its own, so lastKiller can't credit it. bondKiller was
                    // set on the DB user's -activate (which comes AFTER the DB user's own
                    // faint), so it applies to exactly this next faint. Consume it here.
                    Pick? killer = bondKiller;
                    var killerAlly = false;
                    bondKiller = null;
                    if (killer is null && !selfKo && lastKiller.TryGetValue(sid, out var lk)) { killer = lk.pick; killerAlly = lk.ally; }
                    if (slot.Pick is not null)
                    {
                        // Attribute the KO: an enemy killer scores a Kill, a same-side
                        // killer an AlliesKoed, and no killer at all (self-KO, or a source
                        // we don't yet attribute) is the victim's own SelfKos, so every
                        // faint lands in exactly one of the three.
                        if (killer is not null && !ReferenceEquals(killer, slot.Pick))
                        {
                            if (killerAlly) Stat(killer).AlliesKoed++; else Stat(killer).Kills++;
                        }
                        else Stat(slot.Pick).SelfKos++;
                    }
                    break;
                }

                case "win":
                case "tie":
                    // The game is over: everyone still on the field and not fainted
                    // (Hp > 0, a faint sets it to 0) "finished" the battle.
                    foreach (var sid in ActiveSlots)
                        if (slots.TryGetValue(sid, out var occ) && occ.Pick is not null && occ.Hp > 0)
                            Stat(occ.Pick).Finished = true;
                    break;
            }
        }
        return new Result(stats, turns, uncredited);
    }

    /// <summary>
    /// The HP-restoring "absorb" abilities: they heal their HOLDER when hit by a move
    /// of a matching type (Water Absorb / Dry Skin, Water; Volt Absorb, Electric;
    /// Earth Eater, Ground). Their -heal carries [of] the attacker whose move
    /// triggered it, NOT a healer, so the HP is self-recovery. Ability heals that
    /// really do heal another mon (e.g. Hospitality) are deliberately NOT here.
    /// </summary>
    private static bool IsAbsorbHealAbility(string? name) => name is not null && ToId(name) is
        "waterabsorb" or "voltabsorb" or "eartheater" or "dryskin";

    /// <summary>Showdown-style id: lowercase, alphanumerics only.</summary>
    public static string ToId(string s)
    {
        Span<char> buf = stackalloc char[s.Length];
        var n = 0;
        foreach (var c in s)
            if (char.IsLetterOrDigit(c)) buf[n++] = char.ToLowerInvariant(c);
        return new string(buf[..n]);
    }

    /// <summary>
    /// Species id with the mega suffix stripped, so a mon drafted as "M-Salamence"
    /// (sprite "salamence-mega") and the replay's base "Salamence" both key to the
    /// same pick. Regional/other forms are kept, they're distinct draft picks.
    /// </summary>
    public static string BaseId(string species)
    {
        var id = ToId(species);
        if (id.EndsWith("megax") || id.EndsWith("megay")) return id[..^5];
        if (id.EndsWith("mega")) return id[..^4];
        return id;
    }

    /// <summary>
    /// Resolves a log species against a base-id map, falling back to the base form when
    /// a form that shares its draft entry (Keldeo-Resolute, Palafin-Hero, Aegislash-Blade,
    /// Mimikyu-Busted…) isn't itself drafted: strip the trailing form segment and retry.
    /// A drafted form (Rotom-Wash, Deoxys-Speed) matches directly, so it never reaches the
    /// fallback. <paramref name="forme"/> is the stripped segment when the fallback matched.
    /// </summary>
    public static T? ResolveInMap<T>(Dictionary<string, T> map, string species, out string? forme) where T : class
    {
        forme = null;
        if (map.TryGetValue(ToId(species), out var hit) || map.TryGetValue(BaseId(species), out hit))
            return hit;
        var dash = species.LastIndexOf('-');
        if (dash <= 0 || !map.TryGetValue(BaseId(species[..dash]), out hit))
            return null;
        forme = species[(dash + 1)..];
        return hit;
    }

    public static T? ResolveInMap<T>(Dictionary<string, T> map, string species) where T : class =>
        ResolveInMap(map, species, out _);

    /// <summary>How many distinct drafted entries in <paramref name="map"/> the species resolve to,
    /// so a mon seen under two names (team preview and its battle forme) counts once.</summary>
    public static int CountOwned<T>(Dictionary<string, T> map, IEnumerable<string> species) where T : class =>
        species.Select(s => ResolveInMap(map, s)).OfType<T>().Distinct().Count();

    /// <summary>Each team's base-id → pick map, keyed by name and sprite, so a log's
    /// "Salamence" resolves to a pick drafted as "M-Salamence". Picks need their PokemonEntry.</summary>
    public static Dictionary<int, Dictionary<string, Pick>> PickMaps(IEnumerable<Pick> picks)
    {
        var maps = new Dictionary<int, Dictionary<string, Pick>>();
        foreach (var pick in picks)
        {
            if (!maps.TryGetValue(pick.TeamId, out var map))
                maps[pick.TeamId] = map = [];
            map[BaseId(pick.PokemonEntry.Name)] = pick;
            if (!string.IsNullOrEmpty(pick.PokemonEntry.Sprite))
                map[BaseId(pick.PokemonEntry.Sprite)] = pick;
        }
        return maps;
    }

    /// <summary>Scrapes one game between two teams, the home team on <paramref name="homeSide"/>.</summary>
    public static Result ScrapeGame(
        string log,
        string homeSide,
        int homeTeamId,
        int awayTeamId,
        Dictionary<int, Dictionary<string, Pick>> pickMaps) =>
        Scrape(log, (side, species) =>
            pickMaps.TryGetValue(side == homeSide ? homeTeamId : awayTeamId, out var map)
                ? ResolveInMap(map, species)
                : null);

    /// <summary>True if two slot ids share a side (p1a/p1b, or p2a/p2b).</summary>
    private static bool SameSide(string a, string b) =>
        a.Length >= 2 && b.Length >= 2 && a[0] == b[0] && a[1] == b[1];

    /// <summary>"p1a: Nickname" → "p1a" (also handles a bare "p1a").</summary>
    internal static string SlotId(string s)
    {
        var colon = s.IndexOf(':');
        return (colon >= 0 ? s[..colon] : s).Trim();
    }

    /// <summary>An entry hazard that chips a mon on switch-in, credited to its setter.</summary>
    private static bool IsHazard(string from) => from is
        "Stealth Rock" or "Spikes" or "G-Max Steelsurge";

    /// <summary>
    /// Partial-trap moves whose per-turn chip is credited to the trapper. Their
    /// -damage carries no [of] (only "[partiallytrapped]"), so the trapper is picked
    /// up from the "-activate ... [of]" when the trap is set (see bindOwner).
    /// </summary>
    private static bool IsBindMove(string id) => id is
        "whirlpool" or "firespin" or "sandtomb" or "infestation" or "magmastorm"
        or "bind" or "wrap" or "clamp" or "thundercage" or "snaptrap" or "gmaxcentiferno" or "gmaxsandcastle";

    /// <summary>
    /// Damage a mon inflicts on itself. Recoil (Showdown tags it "Recoil" OR "recoil",
    /// hence the case-insensitive compare); Life Orb / Sticky Barb / Black Sludge are
    /// the holder's own item; confusion is a self-hit; Steel Beam / Mind Blown /
    /// Chloroblast are the user's own HP-cost. Own-Orb poison/burn is caught separately
    /// via statusSelf, and a move's plain HP cost / crash via the direct-damage-on-the-
    /// user check, both also self.
    /// </summary>
    private static bool IsSelfSource(string from) => ToId(from) is
        "recoil" or "lifeorb" or "stickybarb" or "confusion" or "blacksludge"
        or "steelbeam" or "mindblown" or "chloroblast"
        // Crash moves that tag their miss-damage (bare crashes are caught by the
        // direct-hit-on-the-user check instead).
        or "highjumpkick" or "jumpkick" or "supercellslam";

    // Moves that faint the user with NO -damage line of their own (the HP they spend
    // is the user's own): booked as self-damage on the ensuing faint. Explosion family,
    // Final Gambit, and the fainting sacrifices (Memento, Healing Wish, Lunar Dance).
    private static readonly HashSet<string> SelfKoMoves =
        ["explosion", "selfdestruct", "mistyexplosion", "finalgambit", "memento", "healingwish", "lunardance"];

    /// <summary>
    /// Damaging weather, credited to whoever set it (tracked in `weather`): Sandstorm
    /// and Hail chip every non-immune mon each turn. Snow (gen 9) does no damage, so
    /// it never appears as a [from] on -damage and isn't listed.
    /// </summary>
    private static bool IsWeather(string from) => from is "Sandstorm" or "Hail";

    /// <summary>
    /// Tag-less per-turn chip whose applier we track ourselves in residualSource (it
    /// carries no [of] on the damage line), so it's credited to that mon as indirect
    /// damage dealt: Curse/Nightmare/Salt Cure (and "trapped", though the partial-trap
    /// chip normally arrives as "[from] move: Bind" and is credited via bindOwner).
    /// Poison/burn are handled before this (their inflictor is remembered, or they're
    /// self via statusSelf); weather via IsWeather. NOT listed here, so they fall
    /// through to the [of] branch, are effects that name their source on the line:
    /// Rocky Helmet, Rough Skin/Iron Barbs, Aftermath, Bad Dreams, Liquid Ooze, Leech
    /// Seed.
    /// </summary>
    private static bool IsResidual(string from) => from is
        "Curse" or "Nightmare" or "Salt Cure" or "trapped";

    /// <summary>Delayed attacks that land two turns later on the targeted slot. Doom
    /// Desire's -start is bare ("Doom Desire"), its -end and Future Sight's carry "move: ".</summary>
    private static bool IsFutureMove(string effect) => ToId(CondName(effect)) is "futuresight" or "doomdesire";

    /// <summary>"p1a: Nickname" | "p1: Alice" | "p1a" → the side "p1"/"p2".</summary>
    private static string SideOf(string s) { var id = SlotId(s); return id.Length >= 2 ? id[..2] : id; }

    /// <summary>"move: Stealth Rock" | "Spikes" → the bare effect name.</summary>
    private static string CondName(string cond)
    {
        cond = cond.Trim();
        var colon = cond.IndexOf(':');
        return colon >= 0 ? cond[(colon + 1)..].Trim() : cond;
    }

    /// <summary>Key for the per-side hazard owner map, e.g. ("p1", "Stealth Rock") → "p1:stealthrock".</summary>
    private static string HazardKey(string side, string name) => side + ":" + ToId(name);

    /// <summary>
    /// Pull the [from] effect and [of] slot. `kind` is the prefix (item/ability/
    /// move) or null for bare effects; `name` is the effect itself (e.g. "brn",
    /// "Rocky Helmet", "Life Dew"), null when there's no [from] tag at all.
    /// </summary>
    private static (string? kind, string? name, string? ofSlot) Tags(string[] parts)
    {
        string? kind = null, name = null, ofSlot = null;
        for (var i = 4; i < parts.Length; i++)
        {
            var t = parts[i].Trim();
            if (t.StartsWith("[from]"))
            {
                var v = t["[from]".Length..].Trim();
                var colon = v.IndexOf(':');
                if (colon >= 0) { kind = v[..colon].Trim(); name = v[(colon + 1)..].Trim(); }
                else { kind = null; name = v; }
            }
            else if (t.StartsWith("[of]"))
            {
                ofSlot = SlotId(t["[of]".Length..].Trim());
            }
        }
        return (kind, name, ofSlot);
    }

    /// <summary>"200/281" | "88/100" | "0 fnt" | "100/100 tox" → fraction 0–1.</summary>
    private static double ParseHp(string s)
    {
        var token = s.Trim().Split(' ')[0];
        var slash = token.IndexOf('/');
        if (slash < 0) return 0; // "0 fnt"
        return double.TryParse(token[..slash], out var cur) &&
               double.TryParse(token[(slash + 1)..], out var max) && max > 0
            ? cur / max : 0;
    }
}
