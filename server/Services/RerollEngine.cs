using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Owns the post-season reroll round. The top of the standings each choose one of
/// their mons to replace, then either take one of the offers from its tier or
/// reject and keep their team. Nothing changes on a roster until every
/// entry is decided (or an admin finishes the round); the swaps are applied
/// together and only then revealed. Shares the draft's lock, since both write picks.
/// </summary>
public class RerollEngine(AppDbContext db, IDraftNotifier notifier, Evolutions evolutions)
{
    /// <summary>How many coaches, from the top of the standings, get a reroll.</summary>
    public const int Slots = 8;

    /// <summary>
    /// The coach's proof, for the anonymous Showdown roster endpoint, that they may see
    /// their own accepted swap before the round completes. Scoped to one round and team.
    /// </summary>
    public static string RosterKey(string secret, int rerollId, int teamId) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"roster:{rerollId}:{teamId}")));

    private const int DefaultOptionsOffered = 3;

    private static readonly SemaphoreSlim GlobalLock = DraftEngine.GlobalLock;

    #region Round lifecycle

    /// <summary>The top <see cref="Slots"/> of the standings, keeping every coach with a kept roll.</summary>
    public static List<StandingRow> Seeds(List<StandingRow> ranked, Reroll? reroll)
    {
        var rolled = reroll?.Entries.Select(e => e.TeamId).ToHashSet() ?? [];
        var seeded = ranked.OrderBy(t => !rolled.Contains(t.TeamId)).Take(Slots).Select(t => t.TeamId).ToHashSet();
        return ranked.Where(t => seeded.Contains(t.TeamId)).ToList();
    }

    /// <summary>
    /// Seeds the teams from the standings and opens the round. Rolls kept from an
    /// aborted round come back as they were left, decided or not.
    /// </summary>
    public async Task<DraftActionResult> StartAsync(int leagueId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var draft = await db.Drafts.FirstOrDefaultAsync(d => d.LeagueId == leagueId, ct);
            if (draft is null) return DraftActionResult.Fail("League has no draft");
            if (draft.State != DraftState.Complete) return DraftActionResult.Fail("The draft isn't complete");
            var reroll = await LoadAsync(leagueId, ct);
            if (reroll is { State: not RerollState.NotStarted }
                || await db.Picks.AnyAsync(p => p.DraftId == draft.Id && p.WasReroll, ct))
                return DraftActionResult.Fail("The reroll has already started");

            var ranked = await Standings.RankAsync(db, leagueId, ct);
            if (ranked.Count == 0) return DraftActionResult.Fail("No teams to reroll");

            var seeds = Seeds(ranked, reroll);
            reroll ??= db.Rerolls.Add(new Reroll { LeagueId = leagueId }).Entity;
            reroll.State = RerollState.Running;
            foreach (var (t, i) in seeds.Select((t, i) => (t, i)))
            {
                var entry = reroll.Entries.FirstOrDefault(e => e.TeamId == t.TeamId);
                if (entry is null) reroll.Entries.Add(entry = new RerollEntry { TeamId = t.TeamId });
                entry.Seed = i + 1;
            }
            await CompleteIfDecidedAsync(reroll, ct);
            await notifier.RerollChangedAsync(leagueId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>Rejects every undecided entry and applies the round.</summary>
    public async Task<DraftActionResult> FinishAsync(int leagueId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var reroll = await LoadAsync(leagueId, ct);
            if (reroll is null || reroll.State != RerollState.Running) return DraftActionResult.Fail("The reroll isn't running");

            // DecidedAt stays null: an abort hands these coaches their decision back.
            foreach (var e in reroll.Entries.Where(e => e.Decision == RerollDecision.Pending))
                e.Decision = RerollDecision.Rejected;
            await CompleteAsync(reroll, ct);
            await notifier.RerollChangedAsync(leagueId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>
    /// Stops the round from any state. A completed round is unapplied first: each
    /// new pick is removed and the mon it replaced goes back on the team. Every roll
    /// is kept, so a restart can't roll it again; the rest of the round is cleared.
    /// </summary>
    public async Task<DraftActionResult> AbortAsync(int leagueId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var reroll = await LoadAsync(leagueId, ct);
            if (reroll is null) return DraftActionResult.Fail("No reroll to abort");
            var newPickIds = reroll.Entries.Where(e => e.NewPick is not null).Select(e => e.NewPick!.Id).ToList();
            if (await db.PokemonStats.AnyAsync(st => newPickIds.Contains(st.PickId) && st.GamesPlayed > 0, ct))
                return DraftActionResult.Fail("Games have been played with rerolled mons");

            foreach (var e in reroll.Entries.Where(e => e.NewPick is not null))
            {
                e.NewPick!.PokemonEntry.DraftedByTeamId = null;
                db.Picks.Remove(e.NewPick);
                if (e.DroppedPick is { } dropped)
                {
                    dropped.ReplacedAt = null;
                    dropped.PokemonEntry.DraftedByTeamId = dropped.TeamId;
                }
            }
            foreach (var e in reroll.Entries.Where(e => e.Decision == RerollDecision.Rejected && e.DecidedAt is null))
                e.Decision = RerollDecision.Pending;
            db.RerollEntries.RemoveRange(reroll.Entries.Where(e => e.DroppedPick is null));
            if (reroll.Entries.Any(e => e.DroppedPick is not null)) reroll.State = RerollState.NotStarted;
            else db.Rerolls.Remove(reroll);
            await db.SaveChangesAsync(ct);
            await notifier.RerollChangedAsync(leagueId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    #endregion

    #region Coach actions

    /// <summary>
    /// Locks in the pick to replace and offers a sample of its tier's undrafted pool.
    /// Calling again with the same pick returns the same offer, so refreshing can't
    /// reroll it.
    /// </summary>
    public async Task<DraftActionResult> OfferAsync(int leagueId, int teamId, int dropPickId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var reroll = await LoadAsync(leagueId, ct);
            var (entry, error) = PendingEntry(reroll, teamId);
            if (entry is null) return DraftActionResult.Fail(error!);

            if (entry.DroppedPick is { } locked)
                return locked.Id == dropPickId
                    ? DraftActionResult.Success()
                    : DraftActionResult.Fail($"You already chose to replace {locked.PokemonEntry.Name}");

            var roster = await ActiveRosterAsync(teamId, ct);
            var drop = roster.FirstOrDefault(p => p.Id == dropPickId);
            if (drop is null) return DraftActionResult.Fail("Pick one of your pokemon to replace");
            var tier = drop.Tier;

            // Same guards as the draft: no second form of a species the team holds, and
            // one mega per team unless the mega is the one being replaced. Nor anything
            // a team mon evolves from, in any form.
            var teamDex = await DraftEngine.TeamDexNumbersAsync(db, teamId, ct);
            teamDex.AddRange(evolutions.PreEvolutionsOf(teamDex));
            var megaElsewhere = roster.Any(p => p.Id != drop.Id && DraftEngine.IsMega(p.PokemonEntry.Name, p.PokemonEntry.Sprite));

            // A mon still referenced by any pick (a replaced one included) can't be
            // picked again. Another coach's open offer and their taken mon are held;
            // what a decided coach passed on goes back to the pool.
            var rerollId = reroll!.Id;
            var pool = await db.Pokemon
                .Where(p => p.LeagueId == leagueId && p.Tier == tier && p.DraftedByTeamId == null
                            && !teamDex.Contains(p.DexNumber)
                            && !db.Picks.Any(pk => pk.PokemonEntryId == p.Id)
                            && !db.RerollOptions.Any(o => o.Entry.RerollId == rerollId && o.PokemonEntryId == p.Id
                                                          && (o.Chosen || o.Entry.Decision == RerollDecision.Pending)))
                .ToListAsync(ct);
            if (megaElsewhere) pool = pool.Where(p => !DraftEngine.IsMega(p.Name, p.Sprite)).ToList();
            if (pool.Count == 0) return DraftActionResult.Fail($"No {tier} tier pokemon left");

            var count = await db.TierRules
                .Where(r => r.LeagueId == leagueId && r.Tier == tier)
                .Select(r => (int?)r.OptionsOffered)
                .FirstOrDefaultAsync(ct) ?? DefaultOptionsOffered;

            entry.DroppedPick = drop;
            entry.Tier = tier;
            foreach (var p in pool.OrderBy(_ => Random.Shared.Next()).Take(count))
                entry.Offered.Add(new RerollOption
                {
                    PokemonEntryId = p.Id,
                    Tier = tier,
                    TeraType = DraftEngine.RollTera(tier, p.Name, p.Sprite),
                });

            await db.SaveChangesAsync(ct);
            await notifier.RerollChangedAsync(leagueId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>Takes an offered mon in place of the pick chosen to replace.</summary>
    public async Task<DraftActionResult> AcceptAsync(int leagueId, int teamId, int pokemonEntryId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var reroll = await LoadAsync(leagueId, ct);
            var (entry, error) = PendingEntry(reroll, teamId);
            if (entry is null) return DraftActionResult.Fail(error!);

            var option = entry.Offered.FirstOrDefault(o => o.PokemonEntryId == pokemonEntryId);
            if (option is null) return DraftActionResult.Fail("That pokemon wasn't offered to you");

            option.Chosen = true;
            entry.Decision = RerollDecision.Accepted;
            entry.DecidedAt = DateTimeOffset.UtcNow;
            await CompleteIfDecidedAsync(reroll!, ct);
            await notifier.RerollChangedAsync(leagueId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    /// <summary>Passes on the reroll; the team stays as drafted.</summary>
    public async Task<DraftActionResult> RejectAsync(int leagueId, int teamId, CancellationToken ct = default)
    {
        await GlobalLock.WaitAsync(ct);
        try
        {
            var reroll = await LoadAsync(leagueId, ct);
            var (entry, error) = PendingEntry(reroll, teamId);
            if (entry is null) return DraftActionResult.Fail(error!);

            entry.Decision = RerollDecision.Rejected;
            entry.DecidedAt = DateTimeOffset.UtcNow;
            await CompleteIfDecidedAsync(reroll!, ct);
            await notifier.RerollChangedAsync(leagueId, ct);
            return DraftActionResult.Success();
        }
        finally { GlobalLock.Release(); }
    }

    #endregion

    #region Helpers

    private Task<Reroll?> LoadAsync(int leagueId, CancellationToken ct) =>
        db.Rerolls
            .Include(r => r.Entries).ThenInclude(e => e.Offered).ThenInclude(o => o.PokemonEntry)
            .Include(r => r.Entries).ThenInclude(e => e.DroppedPick).ThenInclude(p => p!.PokemonEntry)
            .Include(r => r.Entries).ThenInclude(e => e.NewPick).ThenInclude(p => p!.PokemonEntry)
            .AsSplitQuery()
            .FirstOrDefaultAsync(r => r.LeagueId == leagueId, ct);

    private static (RerollEntry? Entry, string? Error) PendingEntry(Reroll? reroll, int teamId)
    {
        if (reroll is null || reroll.State != RerollState.Running) return (null, "The reroll isn't running");
        var entry = reroll.Entries.FirstOrDefault(e => e.TeamId == teamId);
        if (entry is null) return (null, "You don't have a reroll");
        if (entry.Decision != RerollDecision.Pending) return (null, "You've already made your reroll");
        return (entry, null);
    }

    private Task<List<Pick>> ActiveRosterAsync(int teamId, CancellationToken ct) =>
        db.Picks.Include(p => p.PokemonEntry)
            .Where(p => p.TeamId == teamId && p.ReplacedAt == null)
            .ToListAsync(ct);

    private async Task CompleteIfDecidedAsync(Reroll reroll, CancellationToken ct)
    {
        if (reroll.Entries.All(e => e.Decision != RerollDecision.Pending)) await CompleteAsync(reroll, ct);
        else await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Applies every accepted swap in seed order: the dropped pick is marked replaced
    /// and its mon returns to the pool, and a new pick (numbered after the draft's
    /// last) records the chosen mon with the options passed, as a draft pick does.
    /// </summary>
    private async Task CompleteAsync(Reroll reroll, CancellationToken ct)
    {
        var draft = await db.Drafts.FirstAsync(d => d.LeagueId == reroll.LeagueId, ct);
        var nextNumber = await db.Picks.Where(p => p.DraftId == draft.Id).MaxAsync(p => (int?)p.PickNumber, ct) ?? 0;
        var now = DateTimeOffset.UtcNow;

        foreach (var e in reroll.Entries.Where(e => e.Decision == RerollDecision.Accepted).OrderBy(e => e.Seed))
        {
            var chosen = e.Offered.First(o => o.Chosen);
            var dropped = e.DroppedPick!;
            dropped.ReplacedAt = now;
            dropped.PokemonEntry.DraftedByTeamId = null;

            var passed = e.Offered.Where(o => !o.Chosen).Select(o => new
            {
                name = o.PokemonEntry.Name, sprite = o.PokemonEntry.Sprite, dexNumber = o.PokemonEntry.DexNumber,
                tier = o.Tier.ToString(), teraType = o.TeraType,
            }).ToList();

            e.NewPick = new Pick
            {
                DraftId = draft.Id,
                PickNumber = ++nextNumber,
                TeamId = e.TeamId,
                PokemonEntryId = chosen.PokemonEntryId,
                Tier = chosen.Tier,
                TeraType = chosen.TeraType,
                WasReroll = true,
                OtherOptions = passed.Count > 0 ? JsonSerializer.Serialize(passed) : null,
                MadeAt = now,
            };
            chosen.PokemonEntry.DraftedByTeamId = e.TeamId;
        }

        reroll.State = RerollState.Complete;
        await db.SaveChangesAsync(ct);
    }

    #endregion
}
