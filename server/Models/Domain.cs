using System.Linq.Expressions;
using DraftLeague.Web.Services;

namespace DraftLeague.Web.Models;

/// <summary>Draft tiers, most valuable first. Auto-pick walks these in reverse.</summary>
public enum Tier { S, A, B, C }

/// <summary>A mon's tier in the pokédex. X is banned, Z is bad, Untiered is the sheet's "?" or a mon new to the sheet.</summary>
public enum PokedexTier { S, A, B, C, X, Z, Untiered }

public enum DraftState { NotStarted, Running, Paused, Complete }

public enum MatchResult { Pending, HomeWin, AwayWin, Draw }

public enum RerollState { NotStarted, Running, Complete }

public enum RerollDecision { Pending, Accepted, Rejected }

/// <summary>
/// A league is one season of a draft league: its own pokemon pool,
/// roster rules, teams and schedule.
/// </summary>
public class League
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Discord user id of the league owner.</summary>
    public required string OwnerId { get; set; }

    /// <summary>Default pick timeout (24 hours), restored on abort so the
    /// settings panel shows a clean slate for the next draft.</summary>
    public const int DefaultPickTimerSeconds = 86400;

    /// <summary>Default season length, restored on abort alongside the timeout.</summary>
    public const int DefaultSeasonWeeks = 8;

    /// <summary>Seconds each coach gets per pick before auto-pick fires. Default
    /// 24 hours, draft leagues usually pick asynchronously over days.</summary>
    public int PickTimerSeconds { get; set; } = DefaultPickTimerSeconds;

    /// <summary>How many weeks the season runs, the default the round-robin
    /// schedule is generated over. Set before the draft starts.</summary>
    public int SeasonWeeks { get; set; } = DefaultSeasonWeeks;

    /// <summary>A past season played off the site and imported as history. Its results
    /// are final: the site never seeds, schedules or generates games for it.</summary>
    public bool Imported { get; set; }

    /// <summary>Filled in by a dev season simulator. Its coaches are never messaged.</summary>
    public bool Simulated { get; set; }

    public List<Team> Teams { get; set; } = [];
    public List<PokemonEntry> Pool { get; set; } = [];
    public List<TierRule> TierRules { get; set; } = [];
    public List<Match> Matches { get; set; } = [];
    public Draft? Draft { get; set; }
}

/// <summary>
/// Per-league tier configuration. Replaces the old hardcoded
/// TIER_SLOTS_PER_TEAM / TIER_SELECTION_COUNT dictionaries so each
/// league can run its own format.
/// </summary>
public class TierRule
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    public Tier Tier { get; set; }

    /// <summary>How many of this tier each team must draft.</summary>
    public int SlotsPerTeam { get; set; }

    /// <summary>How many random options are offered when a coach picks this tier.</summary>
    public int OptionsOffered { get; set; }
}

/// <summary>A coach's team within a league.</summary>
public class Team
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    public required string Name { get; set; }

    /// <summary>Discord user id of the coach who owns this team.</summary>
    public required string CoachId { get; set; }
    public required string CoachName { get; set; }

    public int Wins { get; set; }
    public int Losses { get; set; }
    public int Draws { get; set; }

    /// <summary>
    /// Total battle turns across every game this team has played, scraped from
    /// the replays. The denominator for each of its mons' Presence. Counts each
    /// turn once (not per field slot), so the team's mons sum to 100% in singles
    /// and 200% in doubles, where two are active per turn.
    /// </summary>
    public int BattleTurns { get; set; }

    /// <summary>The playoff games' share of <see cref="BattleTurns"/>.</summary>
    public int PlayoffBattleTurns { get; set; }

    /// <summary>
    /// Skip tokens left this draft. A coach may skip their turn, deferring the
    /// pick to a later cycle, this many times. The engine resets it to
    /// DraftEngine.MaxSkipsPerTeam when the draft starts (or aborts); this
    /// literal default just covers teams created outside that path.
    /// </summary>
    public int SkipsRemaining { get; set; } = 5;

    /// <summary>Playoff seed (1 = top), frozen from the standings when the regular
    /// season finishes. Null for a team that missed the cut, or before seeding.</summary>
    public int? PlayoffSeed { get; set; }

    public List<Pick> Picks { get; set; } = [];
}

/// <summary>The fields every pokemon row carries, from the source sheet: identity, sprite and battle profile.</summary>
public abstract class PokemonProfile
{
    public required string Name { get; set; }

    /// <summary>National dex number. A fallback sprite key when Sprite is unset.</summary>
    public int DexNumber { get; set; }

    /// <summary>
    /// Pokémon Showdown sprite slug (e.g. "charizard-megay"), from the source
    /// sheet. Distinguishes mega/regional forms that share a dex number, which a
    /// bare dex lookup renders wrong. The client builds the sprite URL from it.
    /// </summary>
    public string? Sprite { get; set; }

    // Battle profile, from the source sheet, shown on the team page. Display
    // only; the draft never reads these.
    public int Hp { get; set; }
    public int Atk { get; set; }
    public int Def { get; set; }
    public int SpAtk { get; set; }
    public int SpDef { get; set; }
    public int Speed { get; set; }
    public string? Type1 { get; set; }
    public string? Type2 { get; set; }
    public string? Ability1 { get; set; }
    public string? Ability2 { get; set; }
    public string? HiddenAbility { get; set; }

    /// <summary>Base stat total, the usual at-a-glance power number.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public int BaseStatTotal => Hp + Atk + Def + SpAtk + SpDef + Speed;

    /// <summary>Copies every profile field (not the name or tier) from another profile.</summary>
    public void CopyProfile(PokemonProfile from)
    {
        DexNumber = from.DexNumber; Sprite = from.Sprite;
        Hp = from.Hp; Atk = from.Atk; Def = from.Def; SpAtk = from.SpAtk; SpDef = from.SpDef; Speed = from.Speed;
        Type1 = from.Type1; Type2 = from.Type2; Ability1 = from.Ability1; Ability2 = from.Ability2;
        HiddenAbility = from.HiddenAbility;
    }
}

/// <summary>One pokemon available in a league's draft pool: the season's draftable S/A/B/C mons only.</summary>
public class PokemonEntry : PokemonProfile
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    /// <summary>The mon's tier in this season.</summary>
    public Tier Tier { get; set; }

    /// <summary>Set once drafted. A null value means still in the pool.</summary>
    public int? DraftedByTeamId { get; set; }
    public Team? DraftedByTeam { get; set; }
}

/// <summary>
/// One mon of a season's pokédex, whatever its tier. The admin edits the tier
/// here; the draftable pool (<see cref="PokemonEntry"/>) is materialised from the
/// S/A/B/C rows.
/// </summary>
public sealed class PokedexEntry : PokemonProfile
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    public PokedexTier Tier { get; set; }
}

/// <summary>
/// One season's override of a move's or item's default legality in the league format. Only rows
/// that differ from the format's default exist.
/// </summary>
public sealed class LeagueBan
{
    public const string MoveKind = "move";
    public const string ItemKind = "item";

    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    /// <summary><see cref="MoveKind"/> or <see cref="ItemKind"/>.</summary>
    public string Kind { get; set; } = "";

    public string ShowdownId { get; set; } = "";

    /// <summary>True when the season bans it, false when the season makes a default ban legal.</summary>
    public bool Banned { get; set; }
}

/// <summary>The draft for a league. One per league.</summary>
public class Draft
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    public DraftState State { get; set; } = DraftState.NotStarted;

    /// <summary>
    /// Flat list of TeamIds in pick order, snake, linear or otherwise.
    /// The engine does not compute order; it just walks this list.
    /// </summary>
    public List<DraftSlot> Order { get; set; } = [];

    /// <summary>Lowest position in Order not yet done, or Order.Count when none is left.</summary>
    public int CurrentIndex { get; set; }

    /// <summary>
    /// The mons saved for the two held positions, cached so a refresh cannot reroll
    /// them. A position's rows go when its turn ends.
    /// </summary>
    public List<OfferedOption> Offered { get; set; } = [];

    public List<Pick> Picks { get; set; } = [];

    /// <summary>Turns passed rather than picked, for the pick feed.</summary>
    public List<DraftSkip> Skips { get; set; } = [];

    /// <summary>Options each coach passed over in a roll, kept out of their later rolls.</summary>
    public List<PassedOption> Passed { get; set; } = [];
}

/// <summary>
/// A coach who has readied up for a draft before it starts. The Start roster is
/// built from these rows, not merely everyone signed in, so participation is an
/// explicit opt-in, and a coach can Leave to opt back out while NotStarted.
/// </summary>
public class DraftParticipant
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public Draft Draft { get; set; } = null!;

    /// <summary>Discord id of the coach who readied up.</summary>
    public required string DiscordId { get; set; }

    /// <summary>When they readied, also the order they join the snake in.</summary>
    public DateTimeOffset ReadyAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>One position in the pick order.</summary>
public class DraftSlot
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public Draft Draft { get; set; } = null!;

    public int Position { get; set; }
    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    /// <summary>True once this turn was picked, skipped or passed over.</summary>
    public bool Done { get; set; }

    /// <summary>True while this position is in the window of two and has a saved set.</summary>
    public bool Held { get; set; }

    /// <summary>When this turn went on the clock. Null while it is not active.</summary>
    public DateTimeOffset? TurnStartedAt { get; set; }

    /// <summary>When this turn's clock expires. Null while it is not active.</summary>
    public DateTimeOffset? PickDeadline { get; set; }
}

/// <summary>A pokemon saved for one held turn, shown to them once they open its tier.</summary>
public class OfferedOption
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public Draft Draft { get; set; } = null!;

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    /// <summary>The order position whose set this mon belongs to.</summary>
    public int Position { get; set; }

    public int PokemonEntryId { get; set; }
    public PokemonEntry PokemonEntry { get; set; } = null!;

    public Tier Tier { get; set; }

    /// <summary>True once the team opened this option's tier and can see it.</summary>
    public bool Revealed { get; set; }

    /// <summary>
    /// The Tera type rolled for this option, C tier only, null otherwise. It's
    /// assigned when the option is offered (so a refresh can't reroll it) and
    /// carries onto the Pick when this option is chosen.
    /// </summary>
    public string? TeraType { get; set; }
}

/// <summary>A completed pick. The authoritative draft record.</summary>
public class Pick
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public Draft Draft { get; set; } = null!;

    public int PickNumber { get; set; }

    /// <summary>The order position this turn was, so a rollback reopens it. Null for older picks.</summary>
    public int? Position { get; set; }

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    public int PokemonEntryId { get; set; }
    public PokemonEntry PokemonEntry { get; set; } = null!;

    public Tier Tier { get; set; }

    /// <summary>True when the clock expired and the engine picked.</summary>
    public bool WasAutoPick { get; set; }

    /// <summary>The Tera type this pick was drafted with, C tier only, else null.</summary>
    public string? TeraType { get; set; }

    /// <summary>
    /// JSON snapshot of the options that were offered this turn but NOT taken,
    /// the roads not travelled, shown in the pick feed. A denormalised
    /// [{name,sprite,dexNumber,tier}] captured at pick time; null for a fresh
    /// auto-pick that never opened a tier (no options to snapshot).
    /// </summary>
    public string? OtherOptions { get; set; }

    public DateTimeOffset MadeAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the coach went on the clock for this pick. Null for picks made before
    /// it was recorded, whose turn began at the draft's previous pick or skip.</summary>
    public DateTimeOffset? TurnStartedAt { get; set; }

    /// <summary>True for a mon taken in the post-season reroll rather than the draft.</summary>
    public bool WasReroll { get; set; }

    /// <summary>
    /// Set when a reroll swapped this mon out. The row stays so the games it
    /// already played keep their stats; rosters read only picks where this is null.
    /// </summary>
    public DateTimeOffset? ReplacedAt { get; set; }

    /// <summary>Battle stats scraped from the season's replays. Null until scored.</summary>
    public PokemonStat? Stat { get; set; }

    /// <summary>The playoff games' share of <see cref="Stat"/>. Null until a playoff game is scored.</summary>
    public PlayoffStat? PlayoffStat { get; set; }
}

/// <summary>
/// A league's reroll round: the top of the standings each swap one mon for a fresh
/// offer from the undrafted pool, or reject and keep their team. Choices stay hidden
/// until every entry is decided, then the swaps are applied together.
/// </summary>
public class Reroll
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    public RerollState State { get; set; } = RerollState.NotStarted;

    public List<RerollEntry> Entries { get; set; } = [];
}

/// <summary>One eligible coach's reroll, seeded by their standing when the round began.</summary>
public class RerollEntry
{
    public int Id { get; set; }
    public int RerollId { get; set; }
    public Reroll Reroll { get; set; } = null!;

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    /// <summary>Order among the round's teams by standings at its start, 1 = first.</summary>
    public int Seed { get; set; }

    /// <summary>The tier of <see cref="DroppedPick"/>, which the offers come from.</summary>
    public Tier? Tier { get; set; }

    public RerollDecision Decision { get; set; } = RerollDecision.Pending;

    /// <summary>The pick the coach chose to replace. Null until they choose; locked after.</summary>
    public int? DroppedPickId { get; set; }
    public Pick? DroppedPick { get; set; }

    /// <summary>The pick the swap created, set when the round completes.</summary>
    public int? NewPickId { get; set; }
    public Pick? NewPick { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public List<RerollOption> Offered { get; set; } = [];
}

/// <summary>A mon offered to a reroll entry. Kept after the round and through an abort, so what was passed stays on record.</summary>
public class RerollOption
{
    public int Id { get; set; }
    public int RerollEntryId { get; set; }
    public RerollEntry Entry { get; set; } = null!;

    public int PokemonEntryId { get; set; }
    public PokemonEntry PokemonEntry { get; set; } = null!;

    public Tier Tier { get; set; }

    /// <summary>Rolled for C tier, as in the draft.</summary>
    public string? TeraType { get; set; }

    public bool Chosen { get; set; }
}

/// <summary>
/// A turn a coach passed rather than picking: a voluntary defer (spending one of
/// their skip tokens) or an auto pass when the clock ran out or nothing was
/// eligible. Recorded so the pick feed can show skips in sequence alongside picks;
/// the counter on Team tracks the allowance, this tracks the history.
/// </summary>
public class DraftSkip
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public Draft Draft { get; set; } = null!;

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    /// <summary>How many picks had been made when this skip happened. The feed
    /// slots the skip in right after the pick with this number.</summary>
    public int AfterPickNumber { get; set; }

    /// <summary>The order position this turn was. Null for older skips.</summary>
    public int? Position { get; set; }

    /// <summary>True when the engine passed the turn (the clock ran out while the coach
    /// held a skip token, or no eligible pokemon were left for the team), rather than a
    /// coach voluntarily spending a skip token.</summary>
    public bool WasAuto { get; set; }

    /// <summary>
    /// The skips whose passed options count as rejections in Draft Stats: a coach's own
    /// skip with a snapshot. An auto skip passed on nothing by choice, so it is left out.
    /// </summary>
    public static readonly Expression<Func<DraftSkip, bool>> CountsAsRejection =
        s => !s.WasAuto && s.OtherOptions != null;

    /// <summary>
    /// JSON snapshot of the options the coach passed on by skipping (everything
    /// that was offered this turn), in the same [{name,sprite,dexNumber,tier}] shape
    /// a pick's OtherOptions uses, so the feed renders the "passed" run identically.
    /// Null when nothing was offered (e.g. an auto-skip with no tier opened).
    /// </summary>
    public string? OtherOptions { get; set; }

    public DateTimeOffset MadeAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the coach went on the clock for this turn, as on <see cref="Pick.TurnStartedAt"/>.</summary>
    public DateTimeOffset? TurnStartedAt { get; set; }
}

/// <summary>
/// A pool entry a coach was offered in a roll and did not take. That exact entry
/// stays out of the same coach's later rolls in this draft; other coaches, and
/// other entries sharing its dex number (Latias and Mega Latias), are unaffected.
/// </summary>
public class PassedOption
{
    public int Id { get; set; }
    public int DraftId { get; set; }
    public Draft Draft { get; set; } = null!;

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    public int PokemonEntryId { get; set; }
    public PokemonEntry PokemonEntry { get; set; } = null!;

    /// <summary>The pick made over it, so rolling that pick back offers it again.
    /// Null when the turn was skipped instead.</summary>
    public int? PickId { get; set; }
    public Pick? Pick { get; set; }
}

/// <summary>
/// Battle stats for one drafted mon (one Pick), scraped from the season's
/// replay logs and accumulated across every game it appeared in, playoffs
/// included.
/// </summary>
public sealed class PokemonStat : MonStatTotals;

/// <summary>
/// The playoff games' share of a mon's <see cref="PokemonStat"/>, so the Stats
/// page can show the regular season alone.
/// </summary>
public sealed class PlayoffStat : MonStatTotals;

/// <summary>
/// One mon's (one Pick's) battle counters summed over a set of games.
/// Damage/heal figures are cumulative percentages of a full HP bar.
/// </summary>
public abstract class MonStatTotals
{
    public int Id { get; set; }
    public int PickId { get; set; }
    public Pick Pick { get; set; } = null!;

    public int GamesPlayed { get; set; }
    /// <summary>Games this mon led, was thrown out first (an initial active mon,
    /// switched in before turn 1), summed across its games.</summary>
    public int Starts { get; set; }
    /// <summary>Games this mon finished, was still on the field and not fainted
    /// when the battle ended, summed across its games.</summary>
    public int Finishes { get; set; }
    public int Kills { get; set; }
    public int Deaths { get; set; }
    /// <summary>Allies this mon knocked out (friendly fire / handing over a damaging
    /// item that finished them), kept apart from Kills.</summary>
    public int AlliesKoed { get; set; }
    /// <summary>Times this mon took itself down with no enemy or ally credited
    /// (Explosion / Final Gambit, self-damage). Deaths = Kills-against + AlliesKoed +
    /// SelfKos across the league.</summary>
    public int SelfKos { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }

    /// <summary>Turns this mon was on the field, summed across its games.</summary>
    public int ActiveTurns { get; set; }

    /// <summary>
    /// Total turns of the games this mon actually played in, summed, i.e. each
    /// game's full turn count added once per game the mon was brought to. The
    /// denominator for in-game ("usage") presence: ActiveTurns / PlayedTurns is
    /// the share of the field it held across only the games it appeared in,
    /// independent of how often it was brought. (Season presence divides
    /// ActiveTurns by the team's BattleTurns across every game instead.)
    /// </summary>
    public int PlayedTurns { get; set; }

    /// <summary>Direct (move) damage dealt to opponents, cumulative % of a full HP bar.</summary>
    public double DamageDealtDirect { get; set; }
    /// <summary>Indirect damage dealt to opponents, hazards, status chip, Rocky Helmet, Leech Seed, cumulative %.</summary>
    public double DamageDealtIndirect { get; set; }
    /// <summary>Direct friendly-fire damage dealt to your own allies (spread moves), cumulative %. Excluded from Dealt by default.</summary>
    public double DamageDealtAllyDirect { get; set; }
    /// <summary>Indirect friendly-fire damage dealt to allies, cumulative % (rare). Excluded from Dealt by default.</summary>
    public double DamageDealtAllyIndirect { get; set; }
    /// <summary>Direct (move) damage taken from opponents, cumulative %.</summary>
    public double DamageTakenDirect { get; set; }
    /// <summary>Indirect damage taken from others, opposing hazards, status, weather, cumulative %.</summary>
    public double DamageTakenIndirect { get; set; }
    /// <summary>Self-inflicted damage, recoil, Life Orb, Toxic/Flame Orb, confusion, crash, HP-cost moves, cumulative %. Kept out of the taken totals.</summary>
    public double DamageTakenSelf { get; set; }
    /// <summary>Self-healing (Recover/Roost/Leftovers/drain…), cumulative %.</summary>
    public double HpRecovered { get; set; }
    /// <summary>Healing given to allies, cumulative %.</summary>
    public double HpHealed { get; set; }
    /// <summary>Healing given to opponents (Heal Pulse on a foe, your Grassy Terrain healing them), cumulative %. Excluded from Healed by default.</summary>
    public double HpHealedEnemy { get; set; }
    public int Crits { get; set; }

    /// <summary>The first turn this mon was on the field, summed over the games it
    /// entered. Start Turn Average is this over <see cref="StartTurnGames"/>.</summary>
    public int StartTurnTotal { get; set; }
    /// <summary>Games this mon entered the field, so a game it sat out on the bench
    /// never pulls its Start Turn Average.</summary>
    public int StartTurnGames { get; set; }

    /// <summary>Adds (<paramref name="sign"/> = +1) or backs out (-1) one game.</summary>
    /// <param name="turns">The game's turn count.</param>
    /// <param name="teamWon">Null for a draw.</param>
    public void Add(
        ReplayStatsScraper.GameStat gs,
        int turns,
        bool? teamWon,
        int sign)
    {
        GamesPlayed += sign;
        Starts += (gs.Started ? 1 : 0) * sign;
        Finishes += (gs.Finished ? 1 : 0) * sign;
        Kills += gs.Kills * sign;
        Deaths += gs.Deaths * sign;
        AlliesKoed += gs.AlliesKoed * sign;
        SelfKos += gs.SelfKos * sign;
        Crits += gs.Crits * sign;
        if (gs.StartTurn > 0)
        {
            StartTurnTotal += gs.StartTurn * sign;
            StartTurnGames += sign;
        }
        ActiveTurns += gs.ActiveTurns * sign;
        PlayedTurns += turns * sign;
        DamageDealtDirect += gs.DealtDirect * sign;
        DamageDealtIndirect += gs.DealtIndirect * sign;
        DamageDealtAllyDirect += gs.DealtAllyDirect * sign;
        DamageDealtAllyIndirect += gs.DealtAllyIndirect * sign;
        DamageTakenDirect += gs.TakenDirect * sign;
        DamageTakenIndirect += gs.TakenIndirect * sign;
        DamageTakenSelf += gs.TakenSelf * sign;
        HpRecovered += gs.Recovered * sign;
        HpHealed += gs.Healed * sign;
        HpHealedEnemy += gs.HealedEnemy * sign;
        if (teamWon == true) Wins += sign;
        else if (teamWon == false) Losses += sign;
    }
}

/// <summary>A scheduled head-to-head between two teams.</summary>
public class Match
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    public int Week { get; set; }

    /// <summary>Bracket round (1 = first) for a playoff game, null for the regular
    /// season. Playoff results never touch Wins/Losses/Draws.</summary>
    public int? PlayoffRound { get; set; }

    /// <summary>The game's position within its playoff round, top of the bracket first.</summary>
    public int? PlayoffSlot { get; set; }

    public int HomeTeamId { get; set; }
    public Team HomeTeam { get; set; } = null!;

    public int AwayTeamId { get; set; }
    public Team AwayTeam { get; set; } = null!;

    public MatchResult Result { get; set; } = MatchResult.Pending;
    public DateTimeOffset? ScheduledFor { get; set; }
    public string? ReplayUrl { get; set; }

    /// <summary>The Showdown room id of the latest official battle playing this match.</summary>
    public string? LiveBattleRoom { get; set; }

    /// <summary>When the first official battle for this match started.</summary>
    public DateTimeOffset? LiveBattleStartedAt { get; set; }

    /// <summary>
    /// The scored battle log for this match, from the headless sim or fetched from
    /// a submitted replay. Kept so the result + per-mon stats can be backed out
    /// (and recomputed) if the replay is changed or removed, without re-fetching.
    /// Null while the match is Pending (no replay).
    /// </summary>
    public string? ReplayLog { get; set; }

    /// <summary>Which battle side ("p1"/"p2") was the home team in ReplayLog, needed
    /// to attribute the stored log's stats back to the right team on a back-out.</summary>
    public string? ReplayHomeSide { get; set; }

    /// <summary>
    /// The two teams as they were actually brought (pokepaste / Showdown export
    /// text), captured straight from the team data (the sim's built teams, or a
    /// reported game's battle input log), NOT parsed from the public replay. Null
    /// until a game with team data is recorded.
    /// </summary>
    public string? HomeTeamExport { get; set; }
    public string? AwayTeamExport { get; set; }

    /// <summary>
    /// Pokémon left standing on each side, read off the submitted replay, the
    /// usual "4-0" style score. Null until a replay has been scored.
    /// </summary>
    public int? HomeScore { get; set; }
    public int? AwayScore { get; set; }

    /// <summary>Discord id of the coach who submitted the replay, and when.</summary>
    public string? ReportedByCoachId { get; set; }
    public DateTimeOffset? ReportedAt { get; set; }

    /// <summary>Discord id of the person who played each side, the team's coach unless
    /// someone else stood in. Null until the game is recorded.</summary>
    public string? HomePlayerId { get; set; }
    public string? AwayPlayerId { get; set; }

    /// <summary>The Showdown name each side played under, from the battle log.</summary>
    public string? HomePlayerName { get; set; }
    public string? AwayPlayerName { get; set; }
}

/// <summary>Where a stored team paste came from. Battle pastes are the teams a recorded match was played with.</summary>
public enum PasteSource { Discord, Sheet, MatchResults, Battle }

/// <summary>How a paste was tied to a game.</summary>
public enum PasteLink { Team, Results, Sheet, Again, Reused, Time, Battle }

/// <summary>A team export (pokepaste text) a coach used in a season, with where it came from.</summary>
public class TeamPaste
{
    public int Id { get; set; }
    public int LeagueId { get; set; }
    public League League { get; set; } = null!;

    /// <summary>Discord id of the coach whose team this is.</summary>
    public required string CoachId { get; set; }
    public required string CoachName { get; set; }

    public PasteSource Source { get; set; }

    /// <summary>Unique identity of the paste in its source, so a re-import updates it in place.</summary>
    public required string SourceKey { get; set; }

    public string? Url { get; set; }
    public string? AuthorId { get; set; }
    public string? AuthorName { get; set; }
    public DateTimeOffset? PostedAt { get; set; }
    public string? Title { get; set; }
    public string? Label { get; set; }
    public string? MessageUrl { get; set; }
    public required string Export { get; set; }

    public List<TeamPasteSet> Sets { get; set; } = [];
    public List<TeamPasteGame> Games { get; set; } = [];
}

/// <summary>One mon of a <see cref="TeamPaste"/>, parsed from its export.</summary>
public class TeamPasteSet
{
    public int Id { get; set; }
    public int TeamPasteId { get; set; }
    public TeamPaste TeamPaste { get; set; } = null!;

    public int Slot { get; set; }
    public required string Species { get; set; }

    /// <summary>Showdown id of the species as written, a leading Mega/Primal turned into the suffix form.</summary>
    public required string SpeciesId { get; set; }

    /// <summary>Id of the species without its form or mega.</summary>
    public required string BaseSpeciesId { get; set; }

    public string? Item { get; set; }
    public string? Ability { get; set; }
    public string? TeraType { get; set; }
    public string? Nature { get; set; }
    public string? Evs { get; set; }
    public string? Ivs { get; set; }
    public int? Level { get; set; }
    public List<string> Moves { get; set; } = [];
    public required string Text { get; set; }
}

/// <summary>A game a <see cref="TeamPaste"/> was brought to, for one side of the match.</summary>
public class TeamPasteGame
{
    public int Id { get; set; }
    public int TeamPasteId { get; set; }
    public TeamPaste TeamPaste { get; set; } = null!;

    public int MatchId { get; set; }
    public Match Match { get; set; } = null!;

    /// <summary>"home" or "away".</summary>
    public required string Side { get; set; }
    public PasteLink How { get; set; }
}

/// <summary>A coach's custom team banner, one per coach across seasons. Kept apart from User and Team so the Discord sync never touches it.</summary>
public sealed class CoachBanner
{
    public required string CoachId { get; set; }
    public string? Title { get; set; }

    /// <summary>Stored file name inside the banners folder, null for the default avatar.</summary>
    public string? ImageFile { get; set; }
}

/// <summary>A nickname and custom sprite for one pick (a mon on one team in one season). Deleted when both are empty.</summary>
public sealed class PickCustom
{
    public const int NicknameMaxLength = 18;

    public int PickId { get; set; }
    public Pick Pick { get; set; } = null!;
    public string? Nickname { get; set; }

    /// <summary>Stored file name inside the sprites folder, null for the stock sprite.</summary>
    public string? SpriteFile { get; set; }
}
