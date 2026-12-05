using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The post-season reroll: the top 8 of the standings each choose a mon to replace,
/// then take an offer from its tier or reject. Choices stay hidden
/// until every entry is decided, then the swaps apply together. Seeds a completed
/// season straight into the DB: ten teams ranked c1..c10 by record, each holding
/// one B and one C pick, with a spare undrafted pool in both tiers.
/// </summary>
public class RerollTests : DraftScenarioBase
{
    private const int Teams = 10;
    private const int SparePerTier = 30;
    private const int OptionsOffered = 3;

    #region Seeding

    private sealed record Season(int LeagueId, int DraftId, Dictionary<string, int> TeamIds);

    private async Task<Season> SeedAsync(DraftState draftState = DraftState.Complete, int spareB = SparePerTier)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var league = new League { Name = "Reroll League", OwnerId = "owner" };
        db.Leagues.Add(league);
        await db.SaveChangesAsync();
        db.TierRules.AddRange(
            new TierRule { LeagueId = league.Id, Tier = Tier.B, SlotsPerTeam = 1, OptionsOffered = OptionsOffered },
            new TierRule { LeagueId = league.Id, Tier = Tier.C, SlotsPerTeam = 1, OptionsOffered = OptionsOffered });
        var draft = new Draft { LeagueId = league.Id, State = draftState };
        db.Drafts.Add(draft);
        await db.SaveChangesAsync();

        var dex = 0;
        PokemonEntry Mon(string name, Tier tier, int? team = null)
        {
            var e = new PokemonEntry
            {
                LeagueId = league.Id, Name = name, Tier = tier, Sprite = name.ToLowerInvariant(),
                DexNumber = ++dex, DraftedByTeamId = team,
            };
            db.Pokemon.Add(e);
            return e;
        }

        var teamIds = new Dictionary<string, int>();
        var pickNo = 0;
        for (var i = 1; i <= Teams; i++)
        {
            var coach = $"c{i}";
            var team = new Team { LeagueId = league.Id, Name = coach, CoachId = coach, CoachName = coach, Wins = Teams - i };
            db.Teams.Add(team);
            await db.SaveChangesAsync();
            teamIds[coach] = team.Id;
            foreach (var tier in new[] { Tier.B, Tier.C })
                db.Picks.Add(new Pick
                {
                    DraftId = draft.Id, PickNumber = ++pickNo, TeamId = team.Id, Tier = tier,
                    PokemonEntry = Mon($"{coach}-{tier}", tier, team.Id),
                });
        }
        for (var i = 0; i < spareB; i++) Mon($"SpareB{i}", Tier.B);
        for (var i = 0; i < SparePerTier; i++) Mon($"SpareC{i}", Tier.C);
        await db.SaveChangesAsync();
        return new Season(league.Id, draft.Id, teamIds);
    }

    private async Task WithDbAsync(Func<AppDbContext, Task> edit)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await edit(db);
        await db.SaveChangesAsync();
    }

    private async Task<HttpClient> AdminAsync() => await Factory.SignedInAsAsync("admin", admin: true);

    private async Task StartAsync(Season s) =>
        (await (await AdminAsync()).PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/start", null)).EnsureSuccessStatusCode();

    private static async Task<JsonElement> GetAsync(HttpClient client, Season s) =>
        await client.GetFromJsonAsync<JsonElement>($"/api/leagues/{s.LeagueId}/reroll");

    private static JsonElement Entry(JsonElement state, int teamId) =>
        state.GetProperty("entries").EnumerateArray().First(e => Int(e, "teamId") == teamId);

    private async Task<int> PickIdAsync(string monName)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Picks.Where(p => p.PokemonEntry.Name == monName).Select(p => p.Id).SingleAsync();
    }

    /// <summary>Asks for an offer in place of the coach's pick of <paramref name="monName"/>.</summary>
    private async Task<HttpResponseMessage> OfferAsync(HttpClient client, Season s, string coach, string monName) =>
        await client.PostAsJsonAsync($"/api/leagues/{s.LeagueId}/reroll/offer",
            new { teamId = s.TeamIds[coach], dropPickId = await PickIdAsync(monName) });

    private static Task<HttpResponseMessage> RejectAsync(HttpClient client, Season s, string coach) =>
        client.PostAsJsonAsync($"/api/leagues/{s.LeagueId}/reroll/reject", new { teamId = s.TeamIds[coach] });

    private static Task<HttpResponseMessage> AcceptAsync(HttpClient client, Season s, string coach, int pokemonEntryId) =>
        client.PostAsJsonAsync($"/api/leagues/{s.LeagueId}/reroll/accept", new { teamId = s.TeamIds[coach], pokemonEntryId });

    /// <summary>Replaces the coach's B pick with the first offer.</summary>
    private async Task<(int Taken, int Dropped)> AcceptFirstBAsync(Season s, string coach)
    {
        var client = await Factory.SignedInAsAsync(coach);
        (await OfferAsync(client, s, coach, $"{coach}-B")).EnsureSuccessStatusCode();
        var taken = Int(Entry(await GetAsync(client, s), s.TeamIds[coach]).GetProperty("offered")[0], "pokemonEntryId");
        (await AcceptAsync(client, s, coach, taken)).EnsureSuccessStatusCode();
        return (taken, await PickIdAsync($"{coach}-B"));
    }

    private async Task RejectRestAsync(Season s, params string[] except)
    {
        for (var i = 1; i <= RerollEngine.Slots; i++)
        {
            var coach = $"c{i}";
            if (except.Contains(coach)) continue;
            (await RejectAsync(await Factory.SignedInAsAsync(coach), s, coach)).EnsureSuccessStatusCode();
        }
    }

    private async Task AbortAsync(Season s) =>
        (await (await AdminAsync()).PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/abort", null)).EnsureSuccessStatusCode();

    private static async Task<int[]> OfferedIdsAsync(HttpClient client, Season s, string coach) =>
        Entry(await GetAsync(client, s), s.TeamIds[coach]).GetProperty("offered").EnumerateArray()
            .Select(o => Int(o, "pokemonEntryId")).ToArray();

    #endregion

    #region Round lifecycle

    [Fact]
    public async Task Start_seeds_the_top_eight_by_standings()
    {
        var s = await SeedAsync();
        var viewer = await Factory.SignedInAsAsync("c1");

        var before = await GetAsync(viewer, s);
        Assert.Equal("NotStarted", Str(before, "state"));
        Assert.Equal(RerollEngine.Slots, before.GetProperty("entries").GetArrayLength());
        Assert.All(before.GetProperty("entries").EnumerateArray(), e => Assert.Equal(Str(e, "coach"), Str(e, "coachId")));

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/start", null)).StatusCode);
        await StartAsync(s);

        var state = await GetAsync(viewer, s);
        Assert.Equal("Running", Str(state, "state"));
        var entries = state.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(Enumerable.Range(1, RerollEngine.Slots).Select(i => $"c{i}"), entries.Select(e => Str(e, "coach")));
        Assert.Equal(Enumerable.Range(1, RerollEngine.Slots), entries.Select(e => Int(e, "seed")));
        Assert.All(entries, e => Assert.Equal(Str(e, "coach"), Str(e, "coachId")));

        var outsider = await Factory.SignedInAsAsync("c9");
        Assert.Equal(HttpStatusCode.BadRequest, (await OfferAsync(outsider, s, "c9", "c9-B")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await (await AdminAsync()).PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/start", null)).StatusCode);
    }

    [Fact]
    public async Task Start_requires_a_complete_draft()
    {
        var s = await SeedAsync(DraftState.Running);
        var res = await (await AdminAsync()).PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/start", null);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Last_decision_applies_every_swap_and_reveals_all_entries()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var (taken, dropped) = await AcceptFirstBAsync(s, "c1");

        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Null((await db.Picks.FindAsync(dropped))!.ReplacedAt);
            Assert.False(await db.Picks.AnyAsync(p => p.WasReroll));
        }

        await RejectRestAsync(s, "c1");

        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var old = await db.Picks.Include(p => p.PokemonEntry).FirstAsync(p => p.Id == dropped);
            Assert.NotNull(old.ReplacedAt);
            Assert.Null(old.PokemonEntry.DraftedByTeamId);

            var added = await db.Picks.Include(p => p.PokemonEntry).SingleAsync(p => p.WasReroll);
            Assert.Equal(taken, added.PokemonEntryId);
            Assert.Equal(s.TeamIds["c1"], added.TeamId);
            Assert.Equal(Tier.B, added.Tier);
            Assert.Equal(Teams * 2 + 1, added.PickNumber);
            Assert.Equal(s.TeamIds["c1"], added.PokemonEntry.DraftedByTeamId);
            Assert.Equal(OptionsOffered - 1, JsonDocument.Parse(added.OtherOptions!).RootElement.GetArrayLength());
        }

        var state = await GetAsync(await Factory.SignedInAsAsync("c9"), s);
        Assert.Equal("Complete", Str(state, "state"));
        var c1 = Entry(state, s.TeamIds["c1"]);
        Assert.Equal("Accepted", Str(c1, "decision"));
        Assert.Equal("c1", Str(c1, "coachId"));
        Assert.Equal("c1-B", Str(c1.GetProperty("dropped"), "name"));
        Assert.Single(c1.GetProperty("offered").EnumerateArray(), o => o.GetProperty("chosen").GetBoolean());
        Assert.Equal("Rejected", Str(Entry(state, s.TeamIds["c2"]), "decision"));

        var c1Client = await Factory.SignedInAsAsync("c1");
        var team = await c1Client.GetFromJsonAsync<JsonElement>("/api/players/c1/team");
        var names = team.GetProperty("mons").EnumerateArray().Select(m => Str(m, "name")).ToList();
        Assert.DoesNotContain("c1-B", names);
        Assert.Equal(2, names.Count);
        Assert.Equal("c1-B", Str(Assert.Single(team.GetProperty("replaced").EnumerateArray()), "name"));

        var roster = await c1Client.GetFromJsonAsync<JsonElement>("/api/showdown/roster/c1");
        var slugs = roster.GetProperty("mons").EnumerateArray().Select(m => Str(m, "name")).ToList();
        Assert.DoesNotContain("c1-B", slugs);
        var rerolled = Str(Assert.Single(team.GetProperty("mons").EnumerateArray(), m => m.GetProperty("wasReroll").GetBoolean()), "name");
        Assert.Contains(rerolled, slugs);

        using (var scope = Factory.Services.CreateScope())
        {
            // season-roster reads the oldest draft, which is otherwise the dev seed's.
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Drafts.Where(d => d.Id != s.DraftId).ExecuteDeleteAsync();
        }
        var season = await c1Client.GetFromJsonAsync<JsonElement>("/api/showdown/season-roster");
        var seasonNames = season.GetProperty("mons").EnumerateArray().Select(m => Str(m, "name")).ToList();
        Assert.DoesNotContain("c1-B", seasonNames);
        Assert.Contains(rerolled, seasonNames);
    }

    [Fact]
    public async Task A_taken_mon_shows_as_owned_only_once_the_round_completes()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var (taken, _) = await AcceptFirstBAsync(s, "c1");
        var viewer = await Factory.SignedInAsAsync("c9");

        async Task<JsonElement> PoolEntry() =>
            (await viewer.GetFromJsonAsync<JsonElement>("/api/pool")).EnumerateArray().First(p => Int(p, "id") == taken);
        Assert.False((await PoolEntry()).GetProperty("drafted").GetBoolean());
        var before = await viewer.GetFromJsonAsync<JsonElement>("/api/players/c1/team");
        Assert.Contains(before.GetProperty("mons").EnumerateArray(), m => Str(m, "name") == "c1-B");

        await RejectRestAsync(s, "c1");

        Assert.Equal("c1", Str(await PoolEntry(), "owner"));
    }

    [Fact]
    public async Task A_rerolled_out_mon_keeps_its_stats_on_the_team()
    {
        var s = await SeedAsync();
        await WithDbAsync(async db =>
            db.PokemonStats.Add(new PokemonStat { PickId = (await db.Picks.SingleAsync(p => p.PokemonEntry.Name == "c1-B")).Id, GamesPlayed = 2, Kills = 3 }));
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c1");
        await RejectRestAsync(s, "c1");

        var team = await (await Factory.SignedInAsAsync("c9")).GetFromJsonAsync<JsonElement>("/api/players/c1/team");
        var stats = Assert.Single(team.GetProperty("replaced").EnumerateArray()).GetProperty("stats");
        Assert.Equal(2, Int(stats, "gp"));
        Assert.Equal(3, Int(stats, "k"));
    }

    [Fact]
    public async Task An_accept_as_the_last_decision_applies_the_swaps()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await RejectRestAsync(s, "c8");
        var (taken, dropped) = await AcceptFirstBAsync(s, "c8");

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotNull((await db.Picks.FindAsync(dropped))!.ReplacedAt);
        Assert.Equal(taken, (await db.Picks.SingleAsync(p => p.WasReroll)).PokemonEntryId);
        Assert.Equal(RerollState.Complete, (await db.Rerolls.SingleAsync()).State);
    }

    [Fact]
    public async Task Finish_rejects_the_undecided_and_completes()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c3");

        (await (await AdminAsync()).PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/finish", null)).EnsureSuccessStatusCode();

        var state = await GetAsync(await Factory.SignedInAsAsync("c1"), s);
        Assert.Equal("Complete", Str(state, "state"));
        Assert.Equal("Accepted", Str(Entry(state, s.TeamIds["c3"]), "decision"));
        Assert.Equal("Rejected", Str(Entry(state, s.TeamIds["c1"]), "decision"));
    }

    [Fact]
    public async Task Abort_after_completion_restores_every_roster()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var (taken, dropped) = await AcceptFirstBAsync(s, "c1");
        await RejectRestAsync(s, "c1");

        await AbortAsync(s);

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Picks.AnyAsync(p => p.WasReroll));
        var old = await db.Picks.Include(p => p.PokemonEntry).FirstAsync(p => p.Id == dropped);
        Assert.Null(old.ReplacedAt);
        Assert.Equal(s.TeamIds["c1"], old.PokemonEntry.DraftedByTeamId);
        Assert.Null((await db.Pokemon.FindAsync(taken))!.DraftedByTeamId);
        Assert.Equal(RerollState.NotStarted, (await db.Rerolls.SingleAsync(r => r.LeagueId == s.LeagueId)).State);
    }

    [Fact]
    public async Task Abort_with_no_rolls_clears_the_round()
    {
        var s = await SeedAsync();
        await StartAsync(s);

        await AbortAsync(s);

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Rerolls.AnyAsync(r => r.LeagueId == s.LeagueId));
    }

    [Fact]
    public async Task An_accepted_roll_and_its_passed_offers_survive_abort_and_restart()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        var (taken, dropped) = await AcceptFirstBAsync(s, "c1");
        var offered = await OfferedIdsAsync(c1, s, "c1");
        var key = Str(await GetAsync(c1, s), "rosterKey");

        await AbortAsync(s);
        Assert.Equal("NotStarted", Str(await GetAsync(c1, s), "state"));
        await StartAsync(s);

        var state = await GetAsync(c1, s);
        var entry = Entry(state, s.TeamIds["c1"]);
        Assert.Equal("Accepted", Str(entry, "decision"));
        Assert.Equal(offered, await OfferedIdsAsync(c1, s, "c1"));
        Assert.Equal(taken, Int(entry.GetProperty("offered").EnumerateArray().Single(o => o.GetProperty("chosen").GetBoolean()), "pokemonEntryId"));
        Assert.Equal(key, Str(state, "rosterKey"));
        Assert.Equal(RerollEngine.Slots, state.GetProperty("entries").GetArrayLength());
        Assert.False((await RejectAsync(c1, s, "c1")).IsSuccessStatusCode);

        await RejectRestAsync(s, "c1");
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pick = await db.Picks.SingleAsync(p => p.WasReroll && p.DraftId == s.DraftId);
        Assert.Equal(taken, pick.PokemonEntryId);
        Assert.NotNull((await db.Picks.FindAsync(dropped))!.ReplacedAt);
    }

    [Fact]
    public async Task A_pending_offer_survives_abort_and_a_coach_who_never_rolled_starts_fresh()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        var c2 = await Factory.SignedInAsAsync("c2");
        (await OfferAsync(c1, s, "c1", "c1-B")).EnsureSuccessStatusCode();
        var offered = await OfferedIdsAsync(c1, s, "c1");
        (await RejectAsync(c2, s, "c2")).EnsureSuccessStatusCode();

        await AbortAsync(s);
        await StartAsync(s);

        Assert.Equal(offered, await OfferedIdsAsync(c1, s, "c1"));
        Assert.False((await OfferAsync(c1, s, "c1", "c1-C")).IsSuccessStatusCode);
        Assert.False(Entry(await GetAsync(c2, s), s.TeamIds["c2"]).GetProperty("done").GetBoolean());
    }

    [Fact]
    public async Task A_kept_roll_keeps_its_slot_when_the_standings_drop_the_coach()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c8");
        await AbortAsync(s);
        await WithDbAsync(async db => (await db.Teams.FindAsync(s.TeamIds["c8"]))!.Wins = 0);

        await StartAsync(s);

        var entries = (await GetAsync(await Factory.SignedInAsAsync("c1"), s)).GetProperty("entries").EnumerateArray()
            .Select(e => Int(e, "teamId")).ToArray();
        Assert.Equal(RerollEngine.Slots, entries.Length);
        Assert.Contains(s.TeamIds["c8"], entries);
        Assert.DoesNotContain(s.TeamIds["c9"], entries);
    }

    [Fact]
    public async Task A_completed_swap_applies_again_after_abort_and_restart()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var (taken, dropped) = await AcceptFirstBAsync(s, "c1");
        await RejectRestAsync(s, "c1");

        await AbortAsync(s);
        await WithDbAsync(async db =>
            Assert.Null((await db.RerollEntries.SingleAsync(e => e.TeamId == s.TeamIds["c1"])).NewPickId));
        await StartAsync(s);
        await RejectRestAsync(s, "c1");

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pick = await db.Picks.SingleAsync(p => p.WasReroll && p.DraftId == s.DraftId);
        Assert.Equal(taken, pick.PokemonEntryId);
        Assert.Equal(pick.Id, (await db.RerollEntries.SingleAsync(e => e.TeamId == s.TeamIds["c1"])).NewPickId);
        Assert.NotNull((await db.Picks.FindAsync(dropped))!.ReplacedAt);
    }

    [Fact]
    public async Task An_aborted_round_shows_only_seeds_until_it_restarts()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c8");
        await AbortAsync(s);
        await WithDbAsync(async db => (await db.Teams.FindAsync(s.TeamIds["c8"]))!.Wins = 0);

        var state = await GetAsync(await Factory.SignedInAsAsync("c8"), s);

        var mine = Entry(state, s.TeamIds["c8"]);
        Assert.False(mine.TryGetProperty("offered", out _));
        Assert.False(mine.TryGetProperty("decision", out _));
        Assert.Equal(JsonValueKind.Null, state.GetProperty("rosterKey").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("myRoster").ValueKind);
    }

    [Fact]
    public async Task Undoing_finish_gives_an_undecided_coach_their_offer_back()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        (await OfferAsync(c1, s, "c1", "c1-B")).EnsureSuccessStatusCode();
        var offered = await OfferedIdsAsync(c1, s, "c1");
        (await (await AdminAsync()).PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/finish", null)).EnsureSuccessStatusCode();

        await AbortAsync(s);
        await StartAsync(s);

        Assert.Equal(offered, await OfferedIdsAsync(c1, s, "c1"));
        Assert.Equal("Pending", Str(Entry(await GetAsync(c1, s), s.TeamIds["c1"]), "decision"));
        (await AcceptAsync(c1, s, "c1", offered[0])).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Kept_rolls_block_draft_rollback_with_their_own_message()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c1");
        await AbortAsync(s);

        var res = await (await AdminAsync()).PostAsync($"/api/drafts/{s.DraftId}/rollback", null);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("Kept rerolls", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Restarting_with_every_roll_decided_completes_the_round()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        for (var i = 1; i <= RerollEngine.Slots; i++)
        {
            var coach = $"c{i}";
            var client = await Factory.SignedInAsAsync(coach);
            (await OfferAsync(client, s, coach, $"{coach}-C")).EnsureSuccessStatusCode();
            (await RejectAsync(client, s, coach)).EnsureSuccessStatusCode();
        }
        await AbortAsync(s);

        await StartAsync(s);

        Assert.Equal("Complete", Str(await GetAsync(await Factory.SignedInAsAsync("c1"), s), "state"));
    }

    [Fact]
    public async Task A_snapshot_restore_keeps_the_rerolled_rosters()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c1");
        await RejectRestAsync(s, "c1");

        var admin = await AdminAsync();
        var snap = await admin.GetFromJsonAsync<JsonElement>($"/api/leagues/{s.LeagueId}/snapshot");
        (await admin.PostAsJsonAsync($"/api/leagues/{s.LeagueId}/snapshot", snap)).EnsureSuccessStatusCode();

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var c1 = await db.Picks.Include(p => p.PokemonEntry).Where(p => p.Team.CoachId == "c1").ToListAsync();
        var replaced = Assert.Single(c1, p => p.ReplacedAt != null);
        Assert.Equal("c1-B", replaced.PokemonEntry.Name);
        Assert.Null(replaced.PokemonEntry.DraftedByTeamId);
        Assert.Single(c1, p => p.WasReroll && p.PokemonEntry.DraftedByTeamId == p.TeamId);
        Assert.False(await db.Rerolls.AnyAsync());

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"/api/drafts/{s.DraftId}/rollback", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/start", null)).StatusCode);
    }

    [Fact]
    public async Task Abort_is_refused_once_games_are_played_with_a_rerolled_mon()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c1");
        await RejectRestAsync(s, "c1");
        await WithDbAsync(async db =>
            db.PokemonStats.Add(new PokemonStat { PickId = (await db.Picks.SingleAsync(p => p.WasReroll)).Id, GamesPlayed = 1 }));

        var res = await (await AdminAsync()).PostAsync($"/api/admin/leagues/{s.LeagueId}/reroll/abort", null);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("Games have been played", await res.Content.ReadAsStringAsync());

        using var scope = Factory.Services.CreateScope();
        var check = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await check.Picks.AnyAsync(p => p.WasReroll));
        Assert.True(await check.Rerolls.AnyAsync());
    }

    [Fact]
    public async Task Draft_abort_clears_the_reroll_and_returns_every_mon()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        await AcceptFirstBAsync(s, "c1");
        await RejectRestAsync(s, "c1");

        (await (await AdminAsync()).PostAsync($"/api/admin/drafts/{s.DraftId}/abort", null)).EnsureSuccessStatusCode();

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Rerolls.AnyAsync());
        Assert.False(await db.RerollEntries.AnyAsync());
        Assert.False(await db.RerollOptions.AnyAsync());
        Assert.False(await db.Picks.AnyAsync());
        Assert.False(await db.Pokemon.AnyAsync(p => p.DraftedByTeamId != null));
    }

    [Fact]
    public async Task Draft_rollback_is_blocked_while_a_reroll_exists()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var res = await (await AdminAsync()).PostAsync($"/api/drafts/{s.DraftId}/rollback", null);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    #endregion

    #region Coach actions

    [Fact]
    public async Task Choices_stay_hidden_from_everyone_else_until_complete()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        (await OfferAsync(c1, s, "c1", "c1-B")).EnsureSuccessStatusCode();

        var own = Entry(await GetAsync(c1, s), s.TeamIds["c1"]);
        Assert.Equal(OptionsOffered, own.GetProperty("offered").GetArrayLength());

        foreach (var other in new[] { await Factory.SignedInAsAsync("c2"), await AdminAsync() })
        {
            var seen = Entry(await GetAsync(other, s), s.TeamIds["c1"]);
            Assert.False(seen.TryGetProperty("offered", out _));
            Assert.False(seen.TryGetProperty("decision", out _));
        }

        (await RejectAsync(c1, s, "c1")).EnsureSuccessStatusCode();
        var done = Entry(await GetAsync(await Factory.SignedInAsAsync("c2"), s), s.TeamIds["c1"]);
        Assert.True(done.GetProperty("done").GetBoolean());
        Assert.False(done.TryGetProperty("decision", out _));
    }

    [Fact]
    public async Task Only_the_coachs_own_key_shows_their_accepted_swap_before_completion()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var (taken, _) = await AcceptFirstBAsync(s, "c1");
        await AcceptFirstBAsync(s, "c2");
        var c1 = await Factory.SignedInAsAsync("c1");
        var c3 = await Factory.SignedInAsAsync("c3");
        (await OfferAsync(c3, s, "c3", "c3-B")).EnsureSuccessStatusCode();
        string takenName;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            takenName = await db.Pokemon.Where(p => p.Id == taken).Select(p => p.Name).SingleAsync();
            // season-roster reads the oldest draft, which is otherwise the dev seed's.
            await db.Drafts.Where(d => d.Id != s.DraftId).ExecuteDeleteAsync();
        }
        var c1Key = Str(await GetAsync(c1, s), "rosterKey");
        var c2Key = Str(await GetAsync(await Factory.SignedInAsAsync("c2"), s), "rosterKey");
        Assert.Equal(JsonValueKind.Null, (await GetAsync(c3, s)).GetProperty("rosterKey").ValueKind);

        async Task<List<string>> Names(string url) =>
            (await c3.GetFromJsonAsync<JsonElement>(url)).GetProperty("mons").EnumerateArray().Select(m => Str(m, "name")).ToList();

        var own = await Names($"/api/showdown/roster/c1?key={Uri.EscapeDataString(c1Key)}");
        Assert.DoesNotContain("c1-B", own);
        Assert.Contains(takenName, own);
        Assert.Equal(2, own.Count);

        foreach (var url in new[] { "/api/showdown/roster/c1", $"/api/showdown/roster/c1?key={Uri.EscapeDataString(c2Key)}", "/api/showdown/roster/c1?key=x" })
        {
            var names = await Names(url);
            Assert.Contains("c1-B", names);
            Assert.DoesNotContain(takenName, names);
        }

        var season = await Names("/api/showdown/season-roster");
        Assert.Contains("c1-B", season);
        Assert.DoesNotContain(takenName, season);
    }

    [Fact]
    public async Task The_pick_chosen_to_replace_is_locked_in_and_sets_the_tier()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        Assert.Equal(HttpStatusCode.BadRequest, (await OfferAsync(c1, s, "c1", "c2-C")).StatusCode);
        (await OfferAsync(c1, s, "c1", "c1-C")).EnsureSuccessStatusCode();
        var own = Entry(await GetAsync(c1, s), s.TeamIds["c1"]);
        Assert.Equal("C", Str(own, "tier"));
        Assert.Equal("c1-C", Str(own.GetProperty("dropped"), "name"));
        Assert.All(own.GetProperty("offered").EnumerateArray(), o => Assert.Equal("C", Str(o, "tier")));

        (await OfferAsync(c1, s, "c1", "c1-C")).EnsureSuccessStatusCode();
        Assert.Equal(own.GetProperty("offered").ToString(), Entry(await GetAsync(c1, s), s.TeamIds["c1"]).GetProperty("offered").ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await OfferAsync(c1, s, "c1", "c1-B")).StatusCode);
    }

    [Fact]
    public async Task Accept_takes_only_an_offered_mon()
    {
        var s = await SeedAsync();
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        (await OfferAsync(c1, s, "c1", "c1-B")).EnsureSuccessStatusCode();
        var offered = Int(Entry(await GetAsync(c1, s), s.TeamIds["c1"]).GetProperty("offered")[0], "pokemonEntryId");

        Assert.Equal(HttpStatusCode.BadRequest, (await AcceptAsync(c1, s, "c1", offered + 1000)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AcceptAsync(c1, s, "c2", offered)).StatusCode);

        (await AcceptAsync(c1, s, "c1", offered)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await RejectAsync(c1, s, "c1")).StatusCode);
    }

    [Fact]
    public async Task No_mon_is_offered_to_two_coaches()
    {
        var s = await SeedAsync(spareB: OptionsOffered);
        await StartAsync(s);
        (await OfferAsync(await Factory.SignedInAsAsync("c1"), s, "c1", "c1-B")).EnsureSuccessStatusCode();

        var res = await OfferAsync(await Factory.SignedInAsAsync("c2"), s, "c2", "c2-B");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task What_a_decided_coach_passed_on_goes_back_to_the_pool()
    {
        var s = await SeedAsync(spareB: OptionsOffered);
        await StartAsync(s);
        var (taken, _) = await AcceptFirstBAsync(s, "c1");

        var c2 = await Factory.SignedInAsAsync("c2");
        (await OfferAsync(c2, s, "c2", "c2-B")).EnsureSuccessStatusCode();
        var passed = Entry(await GetAsync(c2, s), s.TeamIds["c2"]).GetProperty("offered").EnumerateArray()
            .Select(o => Int(o, "pokemonEntryId")).ToList();
        Assert.Equal(OptionsOffered - 1, passed.Count);
        Assert.DoesNotContain(taken, passed);

        var c3 = await Factory.SignedInAsAsync("c3");
        Assert.Equal(HttpStatusCode.BadRequest, (await OfferAsync(c3, s, "c3", "c3-B")).StatusCode);
        (await RejectAsync(c2, s, "c2")).EnsureSuccessStatusCode();
        (await OfferAsync(c3, s, "c3", "c3-B")).EnsureSuccessStatusCode();
        var offered = Entry(await GetAsync(c3, s), s.TeamIds["c3"]).GetProperty("offered").EnumerateArray()
            .Select(o => Int(o, "pokemonEntryId"));
        Assert.Equal(passed.Order(), offered.Order());
    }

    [Fact]
    public async Task No_form_of_a_species_the_team_holds_is_offered()
    {
        var s = await SeedAsync(spareB: OptionsOffered);
        await WithDbAsync(async db =>
        {
            var dex = (await db.Pokemon.SingleAsync(p => p.Name == "c1-C")).DexNumber;
            db.Pokemon.Add(new PokemonEntry { LeagueId = s.LeagueId, Name = "c1-C-Form", Tier = Tier.B, Sprite = "form", DexNumber = dex });
        });
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        (await OfferAsync(c1, s, "c1", "c1-B")).EnsureSuccessStatusCode();

        var names = Entry(await GetAsync(c1, s), s.TeamIds["c1"]).GetProperty("offered").EnumerateArray().Select(o => Str(o, "name"));
        Assert.DoesNotContain("c1-C-Form", names);
    }

    [Fact]
    public async Task No_form_of_anything_a_team_mon_evolves_from_is_offered()
    {
        const int Goomy = 704, Sliggoo = 705, Goodra = 706, Unrelated = 9000;
        var s = await SeedAsync(spareB: 0);
        await WithDbAsync(async db =>
        {
            var goodra = await db.Pokemon.SingleAsync(p => p.Name == "c1-C");
            goodra.Sprite = "goodra";
            goodra.DexNumber = Goodra;
            db.Pokemon.AddRange(
                new PokemonEntry { LeagueId = s.LeagueId, Name = "Sliggoo-H", Tier = Tier.B, Sprite = "sliggoo-hisui", DexNumber = Sliggoo },
                new PokemonEntry { LeagueId = s.LeagueId, Name = "Goomy", Tier = Tier.B, Sprite = "goomy", DexNumber = Goomy },
                new PokemonEntry { LeagueId = s.LeagueId, Name = "Unrelated", Tier = Tier.B, Sprite = "unrelated", DexNumber = Unrelated });
        });
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        (await OfferAsync(c1, s, "c1", "c1-B")).EnsureSuccessStatusCode();

        var names = Entry(await GetAsync(c1, s), s.TeamIds["c1"]).GetProperty("offered").EnumerateArray().Select(o => Str(o, "name"));
        Assert.Equal(["Unrelated"], names);
    }

    [Fact]
    public async Task No_mega_is_offered_while_the_team_holds_one_in_another_tier()
    {
        var s = await SeedAsync(spareB: OptionsOffered);
        await WithDbAsync(async db =>
        {
            (await db.Pokemon.SingleAsync(p => p.Name == "c1-C")).Name = "M-c1-C";
            db.Pokemon.Add(new PokemonEntry { LeagueId = s.LeagueId, Name = "M-SpareB", Tier = Tier.B, Sprite = "sparebmega", DexNumber = 9000 });
        });
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        (await OfferAsync(c1, s, "c1", "c1-B")).EnsureSuccessStatusCode();

        var names = Entry(await GetAsync(c1, s), s.TeamIds["c1"]).GetProperty("offered").EnumerateArray().Select(o => Str(o, "name"));
        Assert.DoesNotContain("M-SpareB", names);
    }

    [Fact]
    public async Task Megas_are_only_offered_in_place_of_the_team_mega()
    {
        var s = await SeedAsync(spareB: 0);
        await WithDbAsync(async db =>
        {
            var mega = await db.Picks.Include(p => p.PokemonEntry).SingleAsync(p => p.PokemonEntry.Name == "c1-B");
            mega.PokemonEntry.Name = "M-c1-B";
            db.Picks.Add(new Pick
            {
                DraftId = s.DraftId, PickNumber = Teams * 2 + 1, TeamId = s.TeamIds["c1"], Tier = Tier.B,
                PokemonEntry = new PokemonEntry
                {
                    LeagueId = s.LeagueId, Name = "c1-B2", Tier = Tier.B, Sprite = "c1-b2", DexNumber = 9000, DraftedByTeamId = s.TeamIds["c1"],
                },
            });
            for (var i = 0; i < OptionsOffered; i++)
                db.Pokemon.Add(new PokemonEntry { LeagueId = s.LeagueId, Name = $"M-SpareB{i}", Tier = Tier.B, Sprite = $"spareb{i}", DexNumber = 9001 + i });
        });
        await StartAsync(s);
        var c1 = await Factory.SignedInAsAsync("c1");
        Assert.Equal(HttpStatusCode.BadRequest, (await OfferAsync(c1, s, "c1", "c1-B2")).StatusCode);
        (await OfferAsync(c1, s, "c1", "M-c1-B")).EnsureSuccessStatusCode();
        var names = Entry(await GetAsync(c1, s), s.TeamIds["c1"]).GetProperty("offered").EnumerateArray().Select(o => Str(o, "name"));
        Assert.All(names, n => Assert.StartsWith("M-SpareB", n));
    }

    #endregion
}
