using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// A mon a coach was offered in a roll and passed over stays out of that coach's later
/// sets, by exact pool entry: passing Latias leaves Mega Latias in play. Other coaches
/// still get it, and passed mons come back only when fresh ones run out.
///
/// Order with two coaches: first, second, second, first, first. The first two turns
/// are on the clock together, so the second coach is blocked from the A tier (holding
/// every A species) whenever the first coach's set must be the whole tier.
/// </summary>
public sealed class PassedOptionTests : DraftScenarioBase
{
    private const string Latias = "Latias";
    private const string MegaLatias = "M-Latias";
    private const string Filler1 = "Pass Filler 1";
    private const string Filler2 = "Pass Filler 2";
    private const string Filler3 = "Pass Filler 3";
    private const int LatiasDex = 380;
    private const int TwoOptions = 2;
    private const int OneOption = 1;
    private const string BlockerPrefix = "Pass Blocker ";

    private static readonly Dictionary<string, (int Dex, string Sprite)> Known = new()
    {
        [Latias] = (LatiasDex, "latias"),
        [MegaLatias] = (LatiasDex, "latias-mega"),
        [Filler1] = (9001, "passfiller1"),
        [Filler2] = (9002, "passfiller2"),
        [Filler3] = (9003, "passfiller3"),
    };

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, DraftEngine, Task<T>> body)
    {
        using var scope = Factory.Services.CreateScope();
        return await body(
            scope.ServiceProvider.GetRequiredService<AppDbContext>(),
            scope.ServiceProvider.GetRequiredService<DraftEngine>());
    }

    /// <summary>
    /// Makes the undrafted A tier exactly <paramref name="names"/>, offering
    /// <see cref="TwoOptions"/> per roll, and empties B and C so an auto-pick reaches A.
    /// <paramref name="blocked"/> is given every A species, so none can be saved for it.
    /// </summary>
    private Task ShapeATierAsync(int draftId, int? blocked, params string[] names) => WithDbAsync(async (db, _) =>
    {
        var leagueId = await db.Drafts.Where(d => d.Id == draftId).Select(d => d.LeagueId).FirstAsync();
        (await db.TierRules.FirstAsync(r => r.LeagueId == leagueId && r.Tier == Tier.A)).OptionsOffered = TwoOptions;

        foreach (var p in await db.Pokemon.Where(p => p.LeagueId == leagueId && p.DraftedByTeamId == null && p.Tier != Tier.S).ToListAsync())
            p.Tier = Tier.S;
        foreach (var (name, (dex, sprite)) in Known)
        {
            var entry = await db.Pokemon.FirstOrDefaultAsync(p => p.LeagueId == leagueId && p.Name == name);
            if (entry is null)
            {
                entry = new PokemonEntry { LeagueId = leagueId, Name = name };
                db.Pokemon.Add(entry);
            }
            entry.DexNumber = dex;
            entry.Sprite = sprite;
            if (entry.DraftedByTeamId == null)
                entry.Tier = names.Contains(name) ? Tier.A : Tier.S;

            var blocker = await db.Pokemon.FirstOrDefaultAsync(p => p.LeagueId == leagueId && p.Name == BlockerPrefix + name);
            if (blocker is null)
            {
                blocker = new PokemonEntry { LeagueId = leagueId, Name = BlockerPrefix + name, Tier = Tier.S, DexNumber = dex };
                db.Pokemon.Add(blocker);
            }
            blocker.DraftedByTeamId = blocked;
        }
        await db.SaveChangesAsync();
        return 0;
    });

    private Task<int> IdOfAsync(int draftId, string name) => WithDbAsync((db, _) =>
        db.Pokemon.Where(p => p.Name == name && p.LeagueId == db.Drafts.First(d => d.Id == draftId).LeagueId)
            .Select(p => p.Id).FirstAsync());

    /// <summary>The A-tier mons revealed to a coach.</summary>
    private Task<List<string>> RevealedNamesAsync(int draftId, int teamId) => WithDbAsync((db, _) =>
        db.OfferedOptions.Where(o => o.DraftId == draftId && o.TeamId == teamId && o.Revealed && o.Tier == Tier.A)
            .Select(o => o.PokemonEntry.Name).OrderBy(n => n).ToListAsync());

    /// <summary>The A-tier mons saved for a coach across every turn they hold.</summary>
    private Task<List<string>> SavedNamesAsync(int draftId, int teamId) => WithDbAsync((db, _) =>
        db.OfferedOptions.Where(o => o.DraftId == draftId && o.TeamId == teamId && o.Tier == Tier.A)
            .Select(o => o.PokemonEntry.Name).OrderBy(n => n).ToListAsync());

    private Task<List<string>> PassedNamesAsync(int draftId, int teamId) => WithDbAsync((db, _) =>
        db.PassedOptions.Where(o => o.DraftId == draftId && o.TeamId == teamId)
            .Select(o => o.PokemonEntry.Name).OrderBy(n => n).ToListAsync());

    private async Task<int> OnClockAsync(HttpClient admin, int draftId) => Int(await StateAsync(admin, draftId), "onClockTeamId");

    private async Task OfferAAsync(int draftId, int teamId) =>
        Assert.True((await WithDbAsync((_, e) => e.OfferOptionsAsync(draftId, teamId, Tier.A))).Ok);

    private async Task PickAsync(int draftId, int teamId, string name)
    {
        var id = await IdOfAsync(draftId, name);
        Assert.True((await WithDbAsync((_, e) => e.MakePickAsync(draftId, teamId, id))).Ok);
    }

    private async Task SkipAsync(int draftId, int teamId) =>
        Assert.True((await WithDbAsync((_, e) => e.SkipPickAsync(draftId, teamId))).Ok);

    private async Task<(HttpClient Admin, int DraftId, int First, int Second)> StartAsync()
    {
        var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2");
        var first = await OnClockAsync(admin, draftId);
        var second = await WithDbAsync((db, _) => db.DraftSlots
            .Where(s => s.DraftId == draftId && s.TeamId != first).Select(s => s.TeamId).FirstAsync());
        return (admin, draftId, first, second);
    }

    /// <summary>First coach rolls A over {passed, Filler1} and takes Filler1.</summary>
    private async Task<(HttpClient Admin, int DraftId, int First, int Second)> PassOverAsync(string passed)
    {
        var (admin, draftId, first, other) = await StartAsync();
        await ShapeATierAsync(draftId, other, passed, Filler1);
        await OfferAAsync(draftId, first);
        Assert.Equal(new[] { passed, Filler1 }.Order(), await RevealedNamesAsync(draftId, first));
        await PickAsync(draftId, first, Filler1);

        var second = await OnClockAsync(admin, draftId);
        Assert.NotEqual(first, second);
        return (admin, draftId, first, second);
    }

    /// <summary>The second coach skips both their turns, leaving the first coach holding the next two.</summary>
    private async Task BackToFirstAsync(HttpClient admin, int draftId, int first, int second)
    {
        await SkipAsync(draftId, second);
        await SkipAsync(draftId, second);
        Assert.Equal(first, await OnClockAsync(admin, draftId));
    }

    [Theory]
    [InlineData(Latias, MegaLatias)]
    [InlineData(MegaLatias, Latias)]
    public async Task A_passed_mon_leaves_the_coachs_rolls_but_its_other_forms_stay(string passed, string otherForm)
    {
        var (admin, draftId, first, second) = await PassOverAsync(passed);
        Assert.Equal(new[] { passed }, await PassedNamesAsync(draftId, first));

        await BackToFirstAsync(admin, draftId, first, second);
        await ShapeATierAsync(draftId, null, passed, otherForm, Filler2);
        await OfferAAsync(draftId, first);

        Assert.Equal(new[] { otherForm, Filler2 }.Order(), await RevealedNamesAsync(draftId, first));
    }

    [Fact]
    public async Task Another_coach_can_still_roll_a_mon_someone_else_passed()
    {
        var (_, draftId, first, second) = await PassOverAsync(Latias);

        await ShapeATierAsync(draftId, null, Latias);
        await OfferAAsync(draftId, second);

        Assert.Equal(new[] { Latias }, await RevealedNamesAsync(draftId, second));
        Assert.Empty(await PassedNamesAsync(draftId, second));
        Assert.Equal(new[] { Latias }, await PassedNamesAsync(draftId, first));
    }

    [Fact]
    public async Task Passed_mons_top_up_a_roll_only_when_fresh_ones_run_short()
    {
        var (admin, draftId, first, second) = await PassOverAsync(Latias);
        await BackToFirstAsync(admin, draftId, first, second);

        await ShapeATierAsync(draftId, null, Latias, Filler2);
        await OfferAAsync(draftId, first);

        Assert.Equal(new[] { Filler2 }, await RevealedNamesAsync(draftId, first));
        Assert.Equal(new[] { Latias, Filler2 }.Order(), await SavedNamesAsync(draftId, first));
    }

    /// <summary>First coach opens A over {Latias, Filler1} and skips, then the second coach skips both turns.</summary>
    private async Task<(int DraftId, int First)> PassBothAndHoldBothAsync()
    {
        var (admin, draftId, first, second) = await StartAsync();
        await ShapeATierAsync(draftId, second, Latias, Filler1);
        await OfferAAsync(draftId, first);
        await SkipAsync(draftId, first);
        await BackToFirstAsync(admin, draftId, first, second);
        return (draftId, first);
    }

    [Fact]
    public async Task A_coach_holding_both_turns_opens_fresh_mons_before_the_ones_they_passed()
    {
        var (draftId, first) = await PassBothAndHoldBothAsync();

        await ShapeATierAsync(draftId, null, Latias, Filler1, Filler2, Filler3);
        await OfferAAsync(draftId, first);

        Assert.Equal(new[] { Filler2, Filler3 }, await RevealedNamesAsync(draftId, first));
    }

    [Fact]
    public async Task A_waiting_set_trades_a_passed_mon_for_a_fresh_one_that_frees_up()
    {
        var (draftId, first) = await PassBothAndHoldBothAsync();
        Assert.Equal(new[] { Filler1, Latias }.Order(), await SavedNamesAsync(draftId, first));

        await ShapeATierAsync(draftId, null, Latias, Filler1, Filler2);
        await WithDbAsync(async (db, _) =>
        {
            var leagueId = await db.Drafts.Where(d => d.Id == draftId).Select(d => d.LeagueId).FirstAsync();
            (await db.TierRules.FirstAsync(r => r.LeagueId == leagueId && r.Tier == Tier.A)).OptionsOffered = OneOption;
            return await db.SaveChangesAsync();
        });
        await OfferAAsync(draftId, first);

        Assert.Equal(new[] { Filler2 }, await RevealedNamesAsync(draftId, first));
    }

    [Fact]
    public async Task A_tier_holding_only_passed_mons_still_rolls_them()
    {
        var (admin, draftId, first, second) = await PassOverAsync(Latias);
        await BackToFirstAsync(admin, draftId, first, second);

        await ShapeATierAsync(draftId, null, Latias);
        await OfferAAsync(draftId, first);

        Assert.Equal(new[] { Latias }, await RevealedNamesAsync(draftId, first));
    }

    [Fact]
    public async Task Skipping_a_turn_passes_everything_it_offered()
    {
        var (_, draftId, first, second) = await StartAsync();
        await ShapeATierAsync(draftId, second, Latias, Filler1);
        await OfferAAsync(draftId, first);
        await SkipAsync(draftId, first);

        Assert.Equal(new[] { Latias, Filler1 }.Order(), await PassedNamesAsync(draftId, first));
        Assert.Equal(0, await WithDbAsync((db, _) => db.PassedOptions.CountAsync(o => o.PickId != null)));
    }

    [Fact]
    public async Task A_skip_with_no_roll_opened_passes_nothing()
    {
        var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2");
        var first = await OnClockAsync(admin, draftId);
        await SkipAsync(draftId, first);
        Assert.True((await WithDbAsync((_, e) => e.AutoPickAsync(draftId))).Ok);

        Assert.Equal(0, await WithDbAsync((db, _) => db.PassedOptions.CountAsync()));
    }

    [Fact]
    public async Task An_auto_pick_prefers_a_mon_the_coach_has_not_passed()
    {
        var (admin, draftId, first, second) = await PassOverAsync(Latias);
        await BackToFirstAsync(admin, draftId, first, second);
        await ShapeATierAsync(draftId, null, Latias, Filler2);

        var pick = await WithDbAsync((_, e) => e.AutoPickAsync(draftId, preferSkip: false));

        Assert.True(pick.Ok);
        Assert.Equal(await IdOfAsync(draftId, Filler2), pick.Pick!.PokemonEntryId);
    }

    [Fact]
    public async Task A_timed_out_open_roll_passes_the_options_not_taken()
    {
        var (_, draftId, first, second) = await StartAsync();
        await WithDbAsync(async (db, _) =>
        {
            (await db.Teams.FirstAsync(t => t.Id == first)).SkipsRemaining = 0;
            return await db.SaveChangesAsync();
        });
        await ShapeATierAsync(draftId, second, Latias, Filler1);
        await OfferAAsync(draftId, first);

        var pick = await WithDbAsync((_, e) => e.AutoPickAsync(draftId, first));

        var taken = await WithDbAsync((db, _) => db.Pokemon.Where(p => p.Id == pick.Pick!.PokemonEntryId).Select(p => p.Name).FirstAsync());
        Assert.Equal(new[] { taken == Latias ? Filler1 : Latias }, await PassedNamesAsync(draftId, first));
    }

    [Fact]
    public async Task Rolling_back_a_pick_returns_the_mons_it_passed()
    {
        var (_, draftId, first, _) = await PassOverAsync(Latias);

        Assert.True((await WithDbAsync((_, e) => e.RollbackAsync(draftId))).Ok);

        Assert.Empty(await PassedNamesAsync(draftId, first));
    }

    [Fact]
    public async Task Aborting_the_draft_clears_every_pass()
    {
        var (_, draftId, _, _) = await PassOverAsync(Latias);

        Assert.True((await WithDbAsync((_, e) => e.AbortAsync(draftId))).Ok);

        Assert.Equal(0, await WithDbAsync((db, _) => db.PassedOptions.CountAsync()));
    }

    [Fact]
    public async Task A_snapshot_restore_keeps_each_coachs_passes()
    {
        var (admin, draftId, first, _) = await PassOverAsync(Latias);
        var leagueId = await WithDbAsync((db, _) => db.Drafts.Where(d => d.Id == draftId).Select(d => d.LeagueId).FirstAsync());
        var coach = await WithDbAsync((db, _) => db.Teams.Where(t => t.Id == first).Select(t => t.CoachId).FirstAsync());

        var snap = await admin.GetFromJsonAsync<JsonElement>($"/api/leagues/{leagueId}/snapshot");
        var passed = snap.GetProperty("passed").EnumerateArray().Single();
        Assert.Equal(Latias, Str(passed, "pokemon"));
        Assert.Equal(1, Int(passed, "pickNumber"));

        (await admin.PostAsJsonAsync($"/api/leagues/{leagueId}/snapshot", snap)).EnsureSuccessStatusCode();

        var restored = await WithDbAsync((db, _) => db.PassedOptions
            .Select(o => new { o.Team.CoachId, o.PokemonEntry.Name, PickNumber = o.Pick!.PickNumber })
            .SingleAsync());
        Assert.Equal((coach, Latias, 1), (restored.CoachId, restored.Name, restored.PickNumber));
    }
}
