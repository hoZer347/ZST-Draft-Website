using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

public record DraftActionResult(bool Ok, string? Error = null, Pick? Pick = null)
{
    public static DraftActionResult Fail(string error) => new(false, error);
    public static DraftActionResult Success(Pick? pick = null) => new(true, Pick: pick);
}

/// <summary>
/// Owns all mutations to a draft. Ported from the original Python
/// DraftSession, with two deliberate changes:
///
///   1. The database is the source of truth, not an in-memory dict. A server
///      restart mid-draft used to lose every tier count and offered option.
///   2. Mutations serialize on a per-draft lock. The Python version could
///      interleave a coach's pick with the timer's auto-pick and burn two
///      slots for one turn.
/// </summary>
public class DraftEngine(AppDbContext db, IDraftNotifier notifier, ILogger<DraftEngine> log)
{
    internal static readonly SemaphoreSlim GlobalLock = new(1, 1);

    /// <summary>How many times a coach may skip (defer) a pick over the draft.</summary>
    public const int MaxSkipsPerTeam = 5;

    /// <summary>Options a roll offers when the tier's rule doesn't say.</summary>
    private const int DefaultOptionsOffered = 3;

    /// <summary>The 18 types plus Stellar, the pool a C-tier option's Tera type
    /// is rolled from.</summary>
    private static readonly string[] TeraTypes =
    [
        "Normal", "Fire", "Water", "Electric", "Grass", "Ice", "Fighting", "Poison", "Ground",
        "Flying", "Psychic", "Bug", "Rock", "Ghost", "Dragon", "Dark", "Steel", "Fairy", "Stellar",
    ];

    private static string RandomTera() => TeraTypes[Random.Shared.Next(TeraTypes.Length)];

    /// <summary>
    /// A mega evolution: the "M-" name prefix or a "-mega" sprite slug, matched WITH
    /// the hyphen so a species that merely contains "mega" (Meganium, Yanmega) isn't
    /// caught. Used both to bar a Tera type and to cap each team at one mega.
    /// </summary>
    public static bool IsMega(string name, string? sprite) =>
        name.StartsWith("M-", StringComparison.OrdinalIgnoreCase)
        || (sprite?.Contains("-mega", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Some C-tier mons are barred from a Tera type by league rule: megas (they
    /// already transform, so a Tera on top is too much) and Shedinja specifically
    /// (Tera would give its 1-HP shell a real defensive typing). Shedinja is matched
    /// by name.
    /// </summary>
    public static bool TeraBarred(string name, string? sprite) =>
        IsMega(name, sprite) || name.Equals("Shedinja", StringComparison.OrdinalIgnoreCase);

    internal static string? RollTera(Tier tier, string name, string? sprite) =>
        tier == Tier.C && !TeraBarred(name, sprite) ? RandomTera() : null;

    /// <summary>
    /// Opens a tier for a coach on the clock, revealing the set saved for them in it.
    ///
    /// The set is saved when the turn goes on the clock and persisted, so calling
    /// this twice in one turn returns the same set. That is load-bearing: without
    /// it a coach can refresh until the sample contains something they like.
    /// </summary>
    public async Task<DraftActionResult> OfferOptionsAsync(int draftId, int teamId, Tier tier, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await LoadAsync(draftId, ct);
            if (draft is null) return DraftActionResult.Fail("Draft not found");
            await HealAsync(draft, ct);
            if (draft.State != DraftState.Running) return DraftActionResult.Fail("Draft is not running");

            var slot = ActiveSlotOf(draft, teamId);
            if (slot is null) return DraftActionResult.Fail("Not your turn");

            if (RemainingSlots(draft, teamId, tier) <= 0)
                return DraftActionResult.Fail($"No {tier} tier slots remaining");

            var mine = SlotOffered(draft, slot);
            var opened = mine.FirstOrDefault(o => o.Revealed);
            if (opened is not null)
            {
                if (opened.Tier == tier) return DraftActionResult.Success();
                return DraftActionResult.Fail($"You already opened the {opened.Tier} tier this turn");
            }

            var saved = mine.Where(o => o.Tier == tier).ToList();
            if (saved.Count == 0) return DraftActionResult.Fail($"No {tier} tier pokemon left");

            foreach (var o in saved) o.Revealed = true;

            await db.SaveChangesAsync(ct);
            await notifier.OptionsOfferedAsync(draft.Id, teamId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>Confirms a pick from the options revealed to the coach this turn.</summary>
    public async Task<DraftActionResult> MakePickAsync(int draftId, int teamId, int pokemonEntryId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await LoadAsync(draftId, ct);
            if (draft is null) return DraftActionResult.Fail("Draft not found");
            await HealAsync(draft, ct);
            if (draft.State != DraftState.Running) return DraftActionResult.Fail("Draft is not running");
            var slot = ActiveSlotOf(draft, teamId);
            if (slot is null) return DraftActionResult.Fail("Not your turn");

            var offered = SlotOffered(draft, slot).FirstOrDefault(o => o.Revealed && o.PokemonEntryId == pokemonEntryId);
            if (offered is null) return DraftActionResult.Fail("That pokemon was not among your options");

            var (pick, started) = await CommitPickAsync(draft, slot, offered.PokemonEntryId, offered.Tier, offered.TeraType, auto: false, ct);
            await notifier.PickMadeAsync(pick, ct);
            await AnnounceTurnAsync(draft, started, ct);
            return DraftActionResult.Success(pick);
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>
    /// The clock expired for whichever acting turn's deadline is earliest. See the
    /// team overload for what it does.
    /// </summary>
    public Task<DraftActionResult> AutoPickAsync(int draftId, CancellationToken ct = default, bool preferSkip = true) =>
        AutoPickCoreAsync(draftId, null, preferSkip, expiredOnly: false, ct);

    /// <summary>
    /// Auto-picks the acting turn whose deadline passed first, and fails when none has,
    /// so a turn that went on the clock since the caller looked is never taken.
    /// </summary>
    public Task<DraftActionResult> AutoPickExpiredAsync(int draftId, CancellationToken ct = default) =>
        AutoPickCoreAsync(draftId, null, preferSkip: true, expiredOnly: true, ct);

    /// <summary>
    /// The clock expired for one team's turn. Picks for the coach so the draft keeps
    /// moving, from the set saved for them, so nothing can be taken from the other
    /// coach on the clock.
    ///
    /// Walks tiers C -> B -> A -> S so an unattended coach loses their least
    /// valuable slot rather than their S pick.
    /// </summary>
    public Task<DraftActionResult> AutoPickAsync(int draftId, int teamId, CancellationToken ct = default, bool preferSkip = true) =>
        AutoPickCoreAsync(draftId, teamId, preferSkip, expiredOnly: false, ct);

    private async Task<DraftActionResult> AutoPickCoreAsync(
        int draftId,
        int? requestedTeamId,
        bool preferSkip,
        bool expiredOnly,
        CancellationToken ct)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await LoadAsync(draftId, ct);
            if (draft is null) return DraftActionResult.Fail("Draft not found");
            await HealAsync(draft, ct);
            if (draft.State != DraftState.Running) return DraftActionResult.Fail("Draft is not running");

            var active = ActiveSlots(draft);
            var slot = requestedTeamId is null
                ? active.OrderBy(s => s.PickDeadline).ThenBy(s => s.Position).FirstOrDefault()
                : active.FirstOrDefault(s => s.TeamId == requestedTeamId);
            if (slot is null) return DraftActionResult.Fail(requestedTeamId is null ? "Draft is complete" : "Not your turn");
            if (expiredOnly && slot.PickDeadline > DateTimeOffset.UtcNow) return DraftActionResult.Fail("No turn has expired");
            var teamId = slot.TeamId;
            var mine = SlotOffered(draft, slot);
            var revealed = mine.Where(o => o.Revealed).ToList();

            // A coach who missed their pick window keeps their agency where we can
            // afford it: while they still hold skip tokens, prefer an auto-SKIP
            // (defer the slot to a later cycle) over forcing a random Pokemon on
            // them. Only once their skips are spent do we fall back to auto-picking
            // a tier (C-S, below). Start lays down enough snake rounds to absorb
            // every team's skips, so a deferred slot comes back around still owed.
            // Callers that just want to force-fill a roster (e.g. tests) pass
            // preferSkip: false.
            if (preferSkip)
            {
                var team = await db.Teams.FirstOrDefaultAsync(t => t.Id == teamId, ct);
                if (team is { SkipsRemaining: > 0 })
                {
                    team.SkipsRemaining--;
                    // Always show what the lapsed turn passed on: the tier they had
                    // open, else the set saved for the lowest tier they still owe.
                    var snapshot = OfferedSnapshot(revealed.Count > 0 ? revealed : LowestOwedSaved(draft, teamId, mine));
                    draft.Skips.Add(new DraftSkip
                    {
                        DraftId = draft.Id, TeamId = teamId, Position = slot.Position,
                        AfterPickNumber = draft.Picks.Count, WasAuto = true, TurnStartedAt = slot.TurnStartedAt,
                        OtherOptions = snapshot,
                    });
                    RecordPassed(draft, slot, null, null);
                    var started = await FinishTurnAsync(draft, slot, ct);

                    log.LogInformation("Auto-skipped for team {Team} in draft {Draft}: {Left} skips left",
                        teamId, draftId, team.SkipsRemaining);
                    await notifier.PickSkippedAsync(draft.Id, teamId, ct);
                    await AnnounceTurnAsync(draft, started, ct);
                    return DraftActionResult.Success();
                }
            }

            // If they already opened a tier, honour it, they were mid-decision.
            var tiers = revealed.Count > 0
                ? new[] { revealed[0].Tier }
                : TiersLowestFirst;

            foreach (var tier in tiers)
            {
                if (RemainingSlots(draft, teamId, tier) <= 0) continue;

                var candidates = (revealed.Count > 0 ? revealed : mine).Where(o => o.Tier == tier).ToList();
                if (candidates.Count == 0) continue;

                var chosen = candidates[Random.Shared.Next(candidates.Count)];
                var (pick, started) = await CommitPickAsync(draft, slot, chosen.PokemonEntryId, tier, chosen.TeraType, auto: true, ct);
                log.LogInformation("Auto-picked {Pokemon} for team {Team} in draft {Draft}",
                    pick.PokemonEntryId, teamId, draftId);

                await notifier.AutoPickedAsync(pick, ct);
                await AnnounceTurnAsync(draft, started, ct);
                return DraftActionResult.Success(pick);
            }

            // Nothing eligible anywhere, skip rather than stall the draft.
            log.LogWarning("Skipping pick {Index} in draft {Draft}: no eligible pokemon for team {Team}",
                slot.Position, draftId, teamId);

            draft.Skips.Add(new DraftSkip
            {
                DraftId = draft.Id, TeamId = teamId, Position = slot.Position,
                AfterPickNumber = draft.Picks.Count, WasAuto = true, TurnStartedAt = slot.TurnStartedAt,
            });
            var startedAfterSkip = await FinishTurnAsync(draft, slot, ct);
            await notifier.PickSkippedAsync(draft.Id, teamId, ct);
            await AnnounceTurnAsync(draft, startedAfterSkip, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>
    /// The coach on the clock defers their pick to a later cycle, spending one of
    /// their skip tokens. The turn advances; because Start lays down enough snake
    /// rounds to absorb every team's skips, the team comes back around with the
    /// slot still owed.
    /// </summary>
    public async Task<DraftActionResult> SkipPickAsync(int draftId, int teamId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await LoadAsync(draftId, ct);
            if (draft is null) return DraftActionResult.Fail("Draft not found");
            await HealAsync(draft, ct);
            if (draft.State != DraftState.Running) return DraftActionResult.Fail("Draft is not running");
            var slot = ActiveSlotOf(draft, teamId);
            if (slot is null) return DraftActionResult.Fail("Not your turn");

            var team = await db.Teams.FirstOrDefaultAsync(t => t.Id == teamId, ct);
            if (team is null) return DraftActionResult.Fail("Team not found");
            if (team.SkipsRemaining <= 0) return DraftActionResult.Fail("No skips remaining");

            team.SkipsRemaining--;
            draft.Skips.Add(new DraftSkip
            {
                DraftId = draft.Id, TeamId = teamId, Position = slot.Position,
                AfterPickNumber = draft.Picks.Count, WasAuto = false, TurnStartedAt = slot.TurnStartedAt,
                // They passed on everything revealed this turn, snapshot it for the feed.
                OtherOptions = OfferedSnapshot(SlotOffered(draft, slot).Where(o => o.Revealed)),
            });
            RecordPassed(draft, slot, null, null);
            var started = await FinishTurnAsync(draft, slot, ct);

            await notifier.PickSkippedAsync(draft.Id, teamId, ct);
            await AnnounceTurnAsync(draft, started, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>Undoes the most recent pick and returns the pokemon to the pool.</summary>
    public async Task<DraftActionResult> RollbackAsync(int draftId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await LoadAsync(draftId, ct);
            if (draft is null) return DraftActionResult.Fail("Draft not found");

            var last = draft.Picks.OrderByDescending(p => p.PickNumber).FirstOrDefault();
            if (last is null) return DraftActionResult.Fail("Nothing to roll back");
            if (await db.Rerolls.AnyAsync(r => r.LeagueId == draft.LeagueId && r.State == RerollState.NotStarted, ct))
                return DraftActionResult.Fail("Kept rerolls block rollback; only aborting the draft clears them");
            if (await db.Rerolls.AnyAsync(r => r.LeagueId == draft.LeagueId, ct) || draft.Picks.Any(p => p.WasReroll))
                return DraftActionResult.Fail("Abort the reroll first");

            // Returning the pokemon to the pool is the step the Python version
            // left to the sheet write; if that failed the pokemon stayed locked.
            var mon = await db.Pokemon.FirstAsync(p => p.Id == last.PokemonEntryId, ct);
            mon.DraftedByTeamId = null;

            db.Picks.Remove(last);
            draft.Picks.Remove(last);

            // Put the clock back on the turn that made that pick, not just one
            // position back, a finished team's turns may have been passed over
            // after the pick, so the previous position isn't necessarily theirs.
            var pickerSlot = last.Position is { } position
                ? draft.Order.FirstOrDefault(s => s.Position == position)
                : draft.Order
                    .Where(s => s.Done && s.Position < draft.CurrentIndex && s.TeamId == last.TeamId)
                    .OrderByDescending(s => s.Position)
                    .FirstOrDefault();
            if (pickerSlot is not null) pickerSlot.Done = false;
            draft.State = DraftState.Running;

            var started = await FillSlotsAsync(draft, ct);
            await notifier.PickRolledBackAsync(draft.Id, last.TeamId, mon.Name, ct);
            await AnnounceTurnAsync(draft, started, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>
    /// Resets a draft to the start line: every pick undone, every pokemon back
    /// in the pool, the clock cleared, back to NotStarted. Used to abandon a
    /// mock and run it again from scratch.
    /// </summary>
    public async Task<DraftActionResult> AbortAsync(int draftId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await LoadAsync(draftId, ct);
            if (draft is null) return DraftActionResult.Fail("Draft not found");

            // Return every drafted pokemon in this league to the pool in one hit.
            await db.Pokemon
                .Where(p => p.LeagueId == draft.LeagueId && p.DraftedByTeamId != null)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.DraftedByTeamId, (int?)null), ct);

            db.Picks.RemoveRange(draft.Picks); // scraped stats cascade with the picks
            db.DraftSkips.RemoveRange(draft.Skips);
            db.OfferedOptions.RemoveRange(draft.Offered);
            await db.PassedOptions.Where(o => o.DraftId == draft.Id).ExecuteDeleteAsync(ct);
            draft.CurrentIndex = 0;
            draft.State = DraftState.NotStarted;
            foreach (var slot in draft.Order) slot.Done = false;
            StopClock(draft);

            // Abort is a full reset, so the settings panel should offer the
            // defaults again for the next draft, not whatever the aborted run
            // was configured with (e.g. a 0s quick-draft timeout).
            draft.League.SeasonWeeks = League.DefaultSeasonWeeks;
            draft.League.PickTimerSeconds = League.DefaultPickTimerSeconds;

            // The schedule is downstream of the draft, clear it too, so a re-run
            // starts from a clean slate rather than fixtures for teams that are
            // about to re-draft.
            await db.Matches.Where(m => m.LeagueId == draft.LeagueId).ExecuteDeleteAsync(ct);
            await db.Rerolls.Where(r => r.LeagueId == draft.LeagueId).ExecuteDeleteAsync(ct);

            // Reset everything the season fed into: skip allowance, standings, playoff
            // seeds and the battle-turn totals behind Presence.
            await db.Teams
                .Where(t => t.LeagueId == draft.LeagueId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.SkipsRemaining, MaxSkipsPerTeam)
                    .SetProperty(t => t.Wins, 0)
                    .SetProperty(t => t.Losses, 0)
                    .SetProperty(t => t.Draws, 0)
                    .SetProperty(t => t.BattleTurns, 0)
                    .SetProperty(t => t.PlayoffBattleTurns, 0)
                    .SetProperty(t => t.PlayoffSeed, (int?)null), ct);

            await db.SaveChangesAsync(ct);
            await notifier.DraftStateChangedAsync(draft.Id, DraftState.NotStarted, ct);
            await notifier.ScheduleChangedAsync(draft.LeagueId, ct);
            await notifier.RerollChangedAsync(draft.LeagueId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>
    /// Starts the draft, building the roster and snake order from whoever has
    /// signed in, not a fixed seeded set. Every real user (the reserved admin
    /// excluded) gets a team if they don't already have one, and the order is
    /// rebuilt over those teams so a restart picks up anyone who joined since.
    /// </summary>
    public async Task<DraftActionResult> StartAsync(int draftId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await LoadAsync(draftId, ct);
            if (draft is null) return DraftActionResult.Fail("Draft not found");
            if (draft.State == DraftState.Running) return DraftActionResult.Fail("Already running");

            // Roster = coaches who readied up for this draft, in the order they
            // did so. Signing in no longer auto-enrols anyone (readiness is opt-in),
            // and the admin plays too if they choose to ready up.
            var readyIds = await db.DraftParticipants
                .Where(p => p.DraftId == draft.Id)
                .OrderBy(p => p.ReadyAt)
                .Select(p => p.DiscordId)
                .ToListAsync(ct);
            var readyUsers = await db.Users
                .Where(u => readyIds.Contains(u.DiscordId))
                .ToListAsync(ct);
            // Preserve ready order (the DB Contains query doesn't guarantee it).
            var players = readyIds
                .Select(id => readyUsers.FirstOrDefault(u => u.DiscordId == id))
                .Where(u => u is not null).Select(u => u!)
                .ToList();
            if (players.Count == 0) return DraftActionResult.Fail("No coaches have readied up yet");

            // Give each player a team in this league if they don't have one.
            var teams = await db.Teams.Where(t => t.LeagueId == draft.LeagueId).ToListAsync(ct);
            var roster = new List<Team>();
            foreach (var u in players)
            {
                var team = teams.FirstOrDefault(t => t.CoachId == u.DiscordId);
                if (team is null)
                {
                    team = new Team { LeagueId = draft.LeagueId, Name = u.Username, CoachId = u.DiscordId, CoachName = u.Username };
                    db.Teams.Add(team);
                }
                else
                {
                    // Keep both fresh, a team first created before the user had a
                    // proper display name (e.g. a /dev/token sign-in names them
                    // after their id) would otherwise stay stuck showing the id.
                    team.Name = u.Username;
                    team.CoachName = u.Username;
                }
                team.SkipsRemaining = MaxSkipsPerTeam; // fresh allowance each draft
                roster.Add(team);
            }
            await db.SaveChangesAsync(ct); // assign team ids before wiring the order

            // Rebuild the snake order. Each team owes Σ SlotsPerTeam picks, plus
            // up to MaxSkipsPerTeam deferrals, so lay down that many rounds and
            // every team is guaranteed enough turns to fill even if it skips the
            // maximum. Finished teams' surplus turns are auto-skipped in FillSlots.
            db.DraftSlots.RemoveRange(draft.Order);
            draft.Order.Clear();
            // Randomise who drafts first: shuffle the roster (Fisher-Yates via
            // Random.Shared) so the snake order doesn't just follow the order coaches
            // readied up in. `roster` itself is left untouched, it's reused below only
            // as an id set, which doesn't care about order.
            var order = roster.ToArray();
            Random.Shared.Shuffle(order);
            var rounds = draft.League.TierRules.Sum(r => r.SlotsPerTeam) + MaxSkipsPerTeam;
            var pos = 0;
            for (var round = 0; round < rounds; round++)
            {
                var seq = round % 2 == 0 ? order : Enumerable.Reverse(order);
                foreach (var t in seq)
                    draft.Order.Add(new DraftSlot { DraftId = draft.Id, Position = pos++, TeamId = t.Id });
            }

            draft.CurrentIndex = 0;
            draft.State = DraftState.Running;
            var started = await FillSlotsAsync(draft, ct);

            // A real draft's league contains exactly this roster. Starting the draft
            // begins a fresh season, so clear the previous schedule + the standings it
            // fed, and delete any team lingering from a prior run, most often the
            // "Sim Coach" teams a simulated season leaves behind. Without this the
            // round-robin laid down next (ScheduleApi.GenerateAsync schedules EVERY
            // team in the league, and skips a league that already has results) would
            // keep the simulated season's games on the schedule. Order matters:
            // matches FK the teams, so they go first.
            await db.Matches.Where(m => m.LeagueId == draft.LeagueId).ExecuteDeleteAsync(ct);

            var rosterIds = roster.Select(t => t.Id).ToHashSet();
            var staleIds = await db.Teams
                .Where(t => t.LeagueId == draft.LeagueId && !rosterIds.Contains(t.Id))
                .Select(t => t.Id)
                .ToListAsync(ct);
            if (staleIds.Count > 0)
            {
                await db.Pokemon
                    .Where(p => p.DraftedByTeamId != null && staleIds.Contains(p.DraftedByTeamId.Value))
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.DraftedByTeamId, (int?)null), ct);
                await db.PokemonStats.Where(s => staleIds.Contains(s.Pick.TeamId)).ExecuteDeleteAsync(ct);
                await db.PlayoffStats.Where(s => staleIds.Contains(s.Pick.TeamId)).ExecuteDeleteAsync(ct);
                await db.Picks.Where(p => staleIds.Contains(p.TeamId)).ExecuteDeleteAsync(ct);
                await db.DraftSkips.Where(s => staleIds.Contains(s.TeamId)).ExecuteDeleteAsync(ct);
                await db.PassedOptions.Where(o => staleIds.Contains(o.TeamId)).ExecuteDeleteAsync(ct);
                await db.DraftSlots.Where(s => staleIds.Contains(s.TeamId)).ExecuteDeleteAsync(ct);
                await db.Teams.Where(t => staleIds.Contains(t.Id)).ExecuteDeleteAsync(ct);
            }

            // Fresh season: clear the standings, playoff seeds and battle-turn totals the
            // old schedule fed.
            await db.Teams
                .Where(t => rosterIds.Contains(t.Id))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Wins, 0)
                    .SetProperty(t => t.Losses, 0)
                    .SetProperty(t => t.Draws, 0)
                    .SetProperty(t => t.BattleTurns, 0)
                    .SetProperty(t => t.PlayoffBattleTurns, 0)
                    .SetProperty(t => t.PlayoffSeed, (int?)null), ct);

            await notifier.DraftStateChangedAsync(draft.Id, DraftState.Running, ct);
            await AnnounceTurnAsync(draft, started, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    // ── internals ──────────────────────────────────────────────────────

    private static readonly Tier[] TiersLowestFirst = [Tier.C, Tier.B, Tier.A, Tier.S];

    /// <summary>How many positions hold a saved set at once.</summary>
    internal const int WindowSize = 2;

    /// <summary>
    /// The options in a pick's OtherOptions JSON shape, so a skip's "passed" run
    /// renders exactly like a pick's. Null when there are none.
    /// </summary>
    private static string? OfferedSnapshot(IEnumerable<OfferedOption> options)
    {
        var offered = options
            .Where(o => o.PokemonEntry is not null)
            .Select(o => new
            {
                name = o.PokemonEntry.Name,
                sprite = o.PokemonEntry.Sprite,
                dexNumber = o.PokemonEntry.DexNumber,
                tier = o.Tier.ToString(),
                teraType = o.TeraType, // C-tier options carry a rolled Tera type
            })
            .ToList();
        return offered.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(offered) : null;
    }

    /// <summary>
    /// The set saved for the lowest tier a team still owes, so a timed-out auto-skip
    /// where the coach never opened a tier still shows the options they lapsed on.
    /// Empty if nothing is saved anywhere.
    /// </summary>
    private List<OfferedOption> LowestOwedSaved(Draft draft, int teamId, List<OfferedOption> mine)
    {
        foreach (var tier in TiersLowestFirst)
        {
            if (RemainingSlots(draft, teamId, tier) <= 0) continue;
            var saved = mine.Where(o => o.Tier == tier).ToList();
            if (saved.Count > 0) return saved;
        }
        return [];
    }

    /// <summary>
    /// Up to <paramref name="count"/> entries in random order, fresh ones first. Passed-over
    /// entries only fill the roll when too few fresh ones are left, so a coach is never
    /// offered fewer options, or left unable to fill a slot, because of what they passed.
    /// Shuffled in memory: ordering by a random Guid is a SQL Server idiom SQLite can't run.
    /// </summary>
    internal static List<T> Roll<T>(IEnumerable<T> fresh, IEnumerable<T> passed, int count) =>
        fresh.OrderBy(_ => Random.Shared.Next())
            .Concat(passed.OrderBy(_ => Random.Shared.Next()))
            .Take(count)
            .ToList();

    private static int OptionsOffered(Draft draft, Tier tier) =>
        draft.League.TierRules.FirstOrDefault(r => r.Tier == tier)?.OptionsOffered ?? DefaultOptionsOffered;

    /// <summary>Keeps every option revealed this turn, other than the one taken, out of the
    /// team's later sets. A pass made with a pick goes when that pick is rolled back.</summary>
    private void RecordPassed(Draft draft, DraftSlot slot, Pick? pick, int? takenId)
    {
        foreach (var o in SlotOffered(draft, slot).Where(o => o.Revealed && o.PokemonEntryId != takenId))
            db.PassedOptions.Add(new PassedOption
            {
                DraftId = draft.Id, TeamId = slot.TeamId, PokemonEntryId = o.PokemonEntryId, Pick = pick,
            });
    }

    private async Task<Draft?> LoadAsync(int draftId, CancellationToken ct)
    {
        var draft = await db.Drafts
            .Include(d => d.League).ThenInclude(l => l.TierRules)
            .Include(d => d.Order)
            .Include(d => d.Offered).ThenInclude(o => o.PokemonEntry) // for the passed-on snapshot
            .Include(d => d.Picks)
            .Include(d => d.Skips)
            // Split query: these are several independent collections (Order, Picks,
            // Offered, TierRules). Loaded in one SQL statement they'd cartesian-
            // multiply, Order × Picks rows, so each pick's load grew with the
            // draft. Separate queries keep every load proportional to the data.
            .AsSplitQuery()
            .FirstOrDefaultAsync(d => d.Id == draftId, ct);
        if (draft is not null) MarkLegacyTurnsDone(draft);
        return draft;
    }

    /// <summary>
    /// A draft from before turns carried their own state has no slot flagged Done or
    /// on the clock; every position before its single current index was played.
    /// </summary>
    private static void MarkLegacyTurnsDone(Draft draft)
    {
        if (draft.CurrentIndex <= 0 || draft.Order.Any(s => s.Done || s.TurnStartedAt != null)) return;
        foreach (var slot in draft.Order.Where(s => s.Position < draft.CurrentIndex))
            slot.Done = true;
    }

    /// <summary>
    /// The turns a coach can act on, in pick order: each team's earliest held turn,
    /// the only one whose clock runs.
    /// </summary>
    internal static List<DraftSlot> ActiveSlots(Draft draft) =>
        draft.Order.Where(s => s.Held && !s.Done && s.TurnStartedAt != null).OrderBy(s => s.Position).ToList();

    /// <summary>
    /// The turns still to be taken if nobody skips, in pick order, the ones on the
    /// clock included. A team's surplus positions past the picks it still owes are
    /// left out, since <see cref="FillSlotsAsync"/> passes over them once it is full.
    /// </summary>
    internal static List<DraftSlot> TurnsAhead(Draft draft)
    {
        var slots = TotalSlots(draft);
        var owed = draft.Order.Select(s => s.TeamId).Distinct().ToDictionary(
            teamId => teamId,
            teamId => slots - draft.Picks.Count(p => p.TeamId == teamId));
        var ahead = new List<DraftSlot>();
        foreach (var slot in draft.Order.Where(s => !s.Done).OrderBy(s => s.Position))
        {
            if (owed[slot.TeamId] <= 0)
                continue;
            owed[slot.TeamId]--;
            ahead.Add(slot);
        }
        return ahead;
    }

    private static DraftSlot? ActiveSlotOf(Draft draft, int teamId) =>
        ActiveSlots(draft).FirstOrDefault(s => s.TeamId == teamId);

    private static List<OfferedOption> SlotOffered(Draft draft, DraftSlot slot) =>
        draft.Offered.Where(o => o.Position == slot.Position).ToList();

    /// <summary>
    /// Brings a running draft in line before a turn acts: open turns with none on the
    /// clock (left over from before parallel turns) get their clocks started, and the
    /// unopened saved sets are rechecked against the pool, which may have changed
    /// since they were saved.
    /// </summary>
    private async Task HealAsync(Draft draft, CancellationToken ct)
    {
        if (draft.State != DraftState.Running || draft.Order.All(s => s.Done))
            return;
        if (ActiveSlots(draft).Count == 0)
        {
            var started = await FillSlotsAsync(draft, ct);
            await AnnounceTurnAsync(draft, started, ct);
            return;
        }
        await AllocateAsync(draft, ct);
        await db.SaveChangesAsync(ct);
    }

    private int RemainingSlots(Draft draft, int teamId, Tier tier)
    {
        var allowed = draft.League.TierRules.FirstOrDefault(r => r.Tier == tier)?.SlotsPerTeam ?? 0;
        var used = draft.Picks.Count(p => p.TeamId == teamId && p.Tier == tier);
        return allowed - used;
    }

    /// <summary>
    /// National dex numbers already on a team, for the "no two forms of the same
    /// species" rule. Reads the drafted mons' real dex number from the pool; 0
    /// (unset) is dropped so it can never block an unrelated mon.
    /// </summary>
    internal static Task<List<int>> TeamDexNumbersAsync(AppDbContext db, int teamId, CancellationToken ct) =>
        db.Pokemon
            .Where(p => p.DraftedByTeamId == teamId && p.DexNumber > 0)
            .Select(p => p.DexNumber)
            .Distinct()
            .ToListAsync(ct);

    /// <summary>What a team's roster rules out: the species it holds (dex 0 is unset and dropped) and whether it has its mega.</summary>
    private sealed record RosterRules(HashSet<int> DexNumbers, bool HasMega);

    private async Task<RosterRules> RosterRulesAsync(int teamId, CancellationToken ct)
    {
        var drafted = await db.Pokemon
            .Where(p => p.DraftedByTeamId == teamId)
            .Select(p => new { p.Name, p.Sprite, p.DexNumber })
            .ToListAsync(ct);
        return new RosterRules(
            drafted.Where(p => p.DexNumber > 0).Select(p => p.DexNumber).ToHashSet(),
            drafted.Any(p => IsMega(p.Name, p.Sprite)));
    }

    /// <summary>
    /// Whether a team may be offered an undrafted mon in a tier: no second form of a
    /// species it holds, and at most one mega. The one place eligibility is decided.
    /// </summary>
    private static bool Eligible(PokemonEntry mon, Tier tier, RosterRules rules) =>
        mon.Tier == tier
        && mon.DraftedByTeamId == null
        && !rules.DexNumbers.Contains(mon.DexNumber)
        && !(rules.HasMega && IsMega(mon.Name, mon.Sprite));

    /// <summary>Total picks a full roster holds, the sum of every tier's slots.</summary>
    private static int TotalSlots(Draft draft) => draft.League.TierRules.Sum(r => r.SlotsPerTeam);

    /// <summary>
    /// A team is full once it has as many picks as a roster holds. Per-tier caps
    /// are enforced at offer time, so a full count means every tier is satisfied.
    /// </summary>
    private bool IsRosterFull(Draft draft, int teamId) =>
        draft.Picks.Count(p => p.TeamId == teamId) >= TotalSlots(draft);

    private bool AllRostersFull(Draft draft) =>
        draft.Order.Select(s => s.TeamId).Distinct().All(t => IsRosterFull(draft, t));

    private async Task<(Pick Pick, List<int> Started)> CommitPickAsync(Draft draft, DraftSlot slot, int pokemonId, Tier tier, string? teraType, bool auto, CancellationToken ct)
    {
        var teamId = slot.TeamId;
        var pick = new Pick
        {
            DraftId = draft.Id,
            // Sequential over actual picks, in the order they happened: with two
            // turns on the clock at once the position order is not the pick order,
            // and skips leave the position sparse.
            PickNumber = draft.Picks.Count + 1,
            Position = slot.Position,
            TeamId = teamId,
            PokemonEntryId = pokemonId,
            Tier = tier,
            WasAutoPick = auto,
            TurnStartedAt = slot.TurnStartedAt,
            TeraType = teraType,
        };
        // Snapshot the options revealed but not taken, before they're cleared,
        // the pick feed shows what the coach passed on. An auto-pick where the
        // coach never opened a tier shows the rest of the set saved in that tier.
        var mine = SlotOffered(draft, slot).Where(o => o.PokemonEntryId != pokemonId).ToList();
        var revealed = mine.Where(o => o.Revealed).ToList();
        var passed = revealed.Count > 0 ? revealed : auto ? mine.Where(o => o.Tier == tier).ToList() : [];
        pick.OtherOptions = OfferedSnapshot(passed);

        db.Picks.Add(pick);
        RecordPassed(draft, slot, pick, pokemonId);

        var mon = await db.Pokemon.FirstAsync(p => p.Id == pokemonId, ct);
        mon.DraftedByTeamId = teamId;

        var started = await FinishTurnAsync(draft, slot, ct);
        return (pick, started);
    }

    /// <summary>Ends a turn: its team's saved mons are released and the next turn takes the slot.</summary>
    private async Task<List<int>> FinishTurnAsync(Draft draft, DraftSlot slot, CancellationToken ct)
    {
        RemoveOffered(draft, SlotOffered(draft, slot));
        MarkDone(slot);
        return await FillSlotsAsync(draft, ct);
    }

    private static void MarkDone(DraftSlot slot)
    {
        slot.Done = true;
        slot.Held = false;
        slot.TurnStartedAt = null;
        slot.PickDeadline = null;
    }

    private void RemoveOffered(Draft draft, IReadOnlyCollection<OfferedOption> rows)
    {
        foreach (var row in rows.ToList())
        {
            db.OfferedOptions.Remove(row);
            draft.Offered.Remove(row);
        }
    }

    /// <summary>
    /// The one place the window is decided: the positions that hold a saved set, the
    /// next two not-done positions in order, whoever they belong to (at the snake's
    /// turn-around one coach holds both).
    /// </summary>
    private static List<int> WantedPositions(Draft draft) =>
        draft.Order.Where(s => !s.Done).OrderBy(s => s.Position).Take(WindowSize).Select(s => s.Position).ToList();

    /// <summary>
    /// Brings the window in line with the order: passes over finished teams,
    /// completes the draft when nobody owes a pick, moves positions in and out of
    /// the window (a position pushed out after a rollback loses its set), starts the
    /// clock of each team's earliest held turn, then tops up the saved sets. Returns
    /// the teams that just went on the clock.
    /// </summary>
    private async Task<List<int>> FillSlotsAsync(Draft draft, CancellationToken ct)
    {
        var started = new List<int>();

        foreach (var slot in draft.Order.Where(s => !s.Done && IsRosterFull(draft, s.TeamId)))
            MarkDone(slot);

        if (AllRostersFull(draft) || draft.Order.All(s => s.Done))
        {
            var justCompleted = draft.State != DraftState.Complete;
            draft.State = DraftState.Complete;
            StopClock(draft);
            RemoveOffered(draft, draft.Offered);
            if (justCompleted)
                await Api.ScheduleApi.ReanchorAfterDraftAsync(db, draft.LeagueId, DateTimeOffset.UtcNow, ct);
        }
        else
        {
            var wanted = WantedPositions(draft);
            foreach (var slot in draft.Order)
            {
                slot.Held = wanted.Contains(slot.Position);
                if (!slot.Held)
                {
                    slot.TurnStartedAt = null;
                    slot.PickDeadline = null;
                }
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var group in draft.Order.Where(s => s.Held).GroupBy(s => s.TeamId))
            {
                var acting = group.OrderBy(s => s.Position).First();
                foreach (var slot in group.Where(s => s != acting))
                {
                    slot.TurnStartedAt = null;
                    slot.PickDeadline = null;
                }
                if (acting.TurnStartedAt is null)
                {
                    acting.TurnStartedAt = now;
                    acting.PickDeadline = now.AddSeconds(draft.League.PickTimerSeconds);
                    started.Add(acting.TeamId);
                }
            }

            var held = draft.Order.Where(s => s.Held).ToList();
            RemoveOffered(draft, draft.Offered
                .Where(o => !held.Any(s => s.Position == o.Position && s.TeamId == o.TeamId))
                .ToList());
        }

        draft.CurrentIndex = draft.Order.Where(s => !s.Done).Select(s => (int?)s.Position).Min() ?? draft.Order.Count;

        // The pick and the released rows must be saved first: allocation reads
        // rosters from the database.
        await db.SaveChangesAsync(ct);
        if (draft.State == DraftState.Running)
        {
            await AllocateAsync(draft, ct);
            await db.SaveChangesAsync(ct);
        }
        return started;
    }

    /// <summary>
    /// Saves a set of mons per tier for each held turn that still owes the tier and
    /// has not opened it. Sets never overlap, every row is eligible for its team (so
    /// a later turn's set is re-checked once the earlier pick lands), and a tier too
    /// scarce for both is split so the earlier position keeps the larger half. Mons a
    /// team passed over this draft only fill its sets when too few fresh ones are left,
    /// and are swapped out of an unopened set once a fresh one is free. A tier a turn
    /// has opened is never touched.
    /// </summary>
    private async Task AllocateAsync(Draft draft, CancellationToken ct)
    {
        var held = draft.Order.Where(s => s.Held).OrderBy(s => s.Position).ToList();
        var pools = new Dictionary<(int Position, Tier Tier), List<PokemonEntry>>();
        var undrafted = await db.Pokemon
            .Where(p => p.LeagueId == draft.LeagueId && p.DraftedByTeamId == null)
            .ToListAsync(ct);
        var rules = new Dictionary<int, RosterRules>();
        foreach (var teamId in held.Select(s => s.TeamId).Distinct())
            rules[teamId] = await RosterRulesAsync(teamId, ct);
        var heldTeams = rules.Keys.ToList();
        var passedRows = await db.PassedOptions
            .Where(o => o.DraftId == draft.Id && heldTeams.Contains(o.TeamId))
            .Select(o => new { o.TeamId, o.PokemonEntryId })
            .ToListAsync(ct);
        var passed = heldTeams.ToDictionary(
            t => t,
            t => passedRows.Where(o => o.TeamId == t).Select(o => o.PokemonEntryId).ToHashSet());

        foreach (var tier in TiersLowestFirst)
        {
            foreach (var slot in held)
            {
                var rows = draft.Offered.Where(o => o.Position == slot.Position && o.Tier == tier).ToList();
                if (RemainingSlots(draft, slot.TeamId, tier) <= 0)
                {
                    RemoveOffered(draft, rows);
                    continue;
                }
                if (rows.Any(o => o.Revealed)) continue;

                var pool = undrafted.Where(p => Eligible(p, tier, rules[slot.TeamId])).ToList();
                var ids = pool.Select(p => p.Id).ToHashSet();
                RemoveOffered(draft, rows.Where(o => !ids.Contains(o.PokemonEntryId)).ToList());

                var taken = draft.Offered.Select(o => o.PokemonEntryId).ToHashSet();
                var freshFree = pool.Count(p => !taken.Contains(p.Id) && !passed[slot.TeamId].Contains(p.Id));
                RemoveOffered(draft, rows
                    .Where(o => draft.Offered.Contains(o) && passed[slot.TeamId].Contains(o.PokemonEntryId))
                    .Take(freshFree)
                    .ToList());
                pools[(slot.Position, tier)] = pool;
            }
        }

        var saved = draft.Offered.Select(o => o.PokemonEntryId).ToHashSet();
        foreach (var tier in TiersLowestFirst)
        {
            var owing = held.Where(s => pools.ContainsKey((s.Position, tier))).ToList();
            if (owing.Count == 0) continue;

            var size = OptionsOffered(draft, tier);
            int SavedCount(DraftSlot slot) => draft.Offered.Count(o => o.Position == slot.Position && o.Tier == tier);

            foreach (var allowPassed in new[] { false, true })
            {
                bool added;
                do
                {
                    added = false;
                    foreach (var slot in owing.Where(s => SavedCount(s) < size))
                    {
                        var mine = passed[slot.TeamId];
                        var free = pools[(slot.Position, tier)]
                            .Where(p => !saved.Contains(p.Id) && (allowPassed || !mine.Contains(p.Id)))
                            .ToList();
                        if (free.Count == 0) continue;

                        var mon = free[Random.Shared.Next(free.Count)];
                        saved.Add(mon.Id);
                        draft.Offered.Add(new OfferedOption
                        {
                            DraftId = draft.Id,
                            TeamId = slot.TeamId,
                            Position = slot.Position,
                            PokemonEntryId = mon.Id,
                            PokemonEntry = mon,
                            Tier = tier,
                            // C tier draws a Tera type now, so the reveal shows a stable one.
                            TeraType = RollTera(tier, mon.Name, mon.Sprite),
                        });
                        added = true;
                    }
                } while (added);
            }

            if (owing.Count < WindowSize) continue;
            bool moved;
            do
            {
                moved = false;
                foreach (var slot in owing.Where(s => SavedCount(s) < size))
                {
                    var other = owing.First(s => s != slot);
                    var gap = SavedCount(other) - SavedCount(slot);
                    var mayTake = owing[0] == slot ? gap > 0 : gap >= WindowSize;
                    if (!mayTake) continue;

                    var eligibleIds = pools[(slot.Position, tier)].Select(p => p.Id).ToHashSet();
                    var movable = draft.Offered
                        .Where(o => o.Position == other.Position && o.Tier == tier && eligibleIds.Contains(o.PokemonEntryId))
                        .ToList();
                    var moving = Roll(
                            movable.Where(o => !passed[slot.TeamId].Contains(o.PokemonEntryId)),
                            movable.Where(o => passed[slot.TeamId].Contains(o.PokemonEntryId)),
                            1)
                        .FirstOrDefault();
                    if (moving is null) continue;

                    moving.Position = slot.Position;
                    moving.TeamId = slot.TeamId;
                    moved = true;
                }
            } while (moved);

            if (owing[0].TeamId == owing[1].TeamId)
                FreshFirst(draft, owing[0], owing[1], tier, passed[owing[0].TeamId]);
        }
    }

    /// <summary>
    /// One coach holding both turns opens the earlier first, so it swaps any mon they
    /// passed over for a fresh one saved in their later turn.
    /// </summary>
    private static void FreshFirst(Draft draft, DraftSlot earlier, DraftSlot later, Tier tier, HashSet<int> passed)
    {
        var stale = draft.Offered.Where(o => o.Position == earlier.Position && o.Tier == tier && passed.Contains(o.PokemonEntryId));
        var fresh = draft.Offered.Where(o => o.Position == later.Position && o.Tier == tier && !passed.Contains(o.PokemonEntryId));
        foreach (var (a, b) in stale.Zip(fresh).ToList())
        {
            a.Position = later.Position;
            b.Position = earlier.Position;
        }
    }

    internal static void StopClock(Draft draft)
    {
        foreach (var slot in draft.Order)
        {
            slot.Held = false;
            slot.TurnStartedAt = null;
            slot.PickDeadline = null;
        }
    }

    private async Task AnnounceTurnAsync(Draft draft, IEnumerable<int> started, CancellationToken ct)
    {
        if (draft.State == DraftState.Complete)
        {
            await notifier.DraftStateChangedAsync(draft.Id, DraftState.Complete, ct);
            return;
        }
        foreach (var teamId in started)
            await notifier.YourTurnAsync(draft.Id, teamId, ct);
    }
}
