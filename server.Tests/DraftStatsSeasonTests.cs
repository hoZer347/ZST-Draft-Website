using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// Draft Stats per season: a past season with three picks, a coach's skip and an auto
/// skip, and the current one with two picks, seeded by hand so every list has one right
/// answer. The auto skip's passed options (Gengar, Mew, Tera Dragon and Ghost) never count.
/// </summary>
public class DraftStatsSeasonTests : IAsyncLifetime
{
    private const string Me = "me-coach";
    private const string MyName = "Me";
    private const string OldCoach = "Old Coach";
    private const string NewCoach = "New Coach";
    private const string AllSeasons = "all";
    private const int UnknownSeason = 987654;
    private const string AutoSkipped = "Gengar";
    private const string AutoSkippedTera = "Dragon";
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);

    private readonly DraftLeagueFactory _factory = new();
    private int _pastId;
    private int _currentId;

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Leagues.ExecuteDeleteAsync();

        var past = new League
        {
            Name = "Past", OwnerId = "owner", Imported = true,
            CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge,
        };
        var current = new League { Name = "Current", OwnerId = "owner" };
        db.Leagues.AddRange(past, current);
        await db.SaveChangesAsync();
        (_pastId, _currentId) = (past.Id, current.Id);

        var pastPool = Pool(past, ("Gengar", Tier.A), ("Snorlax", Tier.B), ("Pikachu", Tier.C), ("Eevee", Tier.C),
            ("Zapdos", Tier.S), ("Mew", Tier.S));
        var currentPool = Pool(current, ("Gengar", Tier.A), ("Snorlax", Tier.B), ("Pikachu", Tier.B), ("Ditto", Tier.C),
            ("Mew", Tier.S), ("Abra", Tier.C));
        db.Pokemon.AddRange(pastPool.Values.Concat(currentPool.Values));

        var oldTeam = new Team { LeagueId = past.Id, Name = OldCoach, CoachName = OldCoach, CoachId = "old-coach" };
        var newTeam = new Team { LeagueId = current.Id, Name = NewCoach, CoachName = NewCoach, CoachId = "new-coach" };
        var myTeam = new Team { LeagueId = current.Id, Name = MyName, CoachName = MyName, CoachId = Me };
        db.Teams.AddRange(oldTeam, newTeam, myTeam);
        var pastDraft = new Draft { LeagueId = past.Id, State = DraftState.Complete };
        var currentDraft = new Draft { LeagueId = current.Id, State = DraftState.Complete };
        db.Drafts.AddRange(pastDraft, currentDraft);
        await db.SaveChangesAsync();

        db.Picks.AddRange(
            Picked(pastDraft, oldTeam, 1, pastPool["Gengar"], null, Passed(pastPool["Snorlax"])),
            Picked(pastDraft, oldTeam, 2, pastPool["Pikachu"], "Water", Passed(pastPool["Eevee"], "Fire")),
            Picked(pastDraft, oldTeam, 3, pastPool["Zapdos"], null),
            Picked(currentDraft, newTeam, 1, currentPool["Snorlax"], null, Passed(currentPool["Mew"])),
            Picked(currentDraft, myTeam, 2, currentPool["Pikachu"], "Fire", Passed(currentPool["Gengar"])));
        db.DraftSkips.Add(new DraftSkip
        {
            DraftId = pastDraft.Id, TeamId = oldTeam.Id, AfterPickNumber = 1,
            OtherOptions = Options(Passed(pastPool["Snorlax"]), Passed(pastPool["Eevee"], "Ice")),
        });
        db.DraftSkips.Add(new DraftSkip
        {
            DraftId = pastDraft.Id, TeamId = oldTeam.Id, AfterPickNumber = 2, WasAuto = true,
            OtherOptions = Options(Passed(pastPool[AutoSkipped], AutoSkippedTera), Passed(pastPool["Mew"], "Ghost")),
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private static Dictionary<string, PokemonEntry> Pool(League league, params (string Name, Tier Tier)[] mons) =>
        mons.ToDictionary(m => m.Name, m => new PokemonEntry
        {
            LeagueId = league.Id, Name = m.Name, Tier = m.Tier, Sprite = m.Name.ToLowerInvariant(), DexNumber = 1,
        });

    private static object Passed(PokemonEntry mon, string? teraType = null) =>
        new { name = mon.Name, sprite = mon.Sprite, dexNumber = mon.DexNumber, tier = mon.Tier.ToString(), teraType };

    private static string Options(params object[] passed) => JsonSerializer.Serialize(passed);

    private static Pick Picked(Draft draft, Team team, int number, PokemonEntry mon, string? teraType, params object[] passed) =>
        new()
        {
            DraftId = draft.Id, TeamId = team.Id, PickNumber = number, PokemonEntry = mon, Tier = mon.Tier,
            TeraType = teraType, OtherOptions = passed.Length == 0 ? null : Options(passed),
        };

    private async Task<JsonElement> StatsAsync(string query)
    {
        var client = await _factory.SignedInAsAsync(Me);
        return await client.GetFromJsonAsync<JsonElement>($"/api/draft-stats{query}");
    }

    private static List<string> Names(JsonElement stats, string list) =>
        stats.GetProperty("pokemon").GetProperty(list).EnumerateArray()
            .Select(e => e.GetProperty("name").GetString()!).ToList();

    private static JsonElement Row(JsonElement stats, string list, string name) =>
        stats.GetProperty("pokemon").GetProperty(list).EnumerateArray()
            .Single(e => e.GetProperty("name").GetString() == name);

    private static List<(string Type, int Count)> Tera(JsonElement stats, string list) =>
        stats.GetProperty("tera").GetProperty(list).EnumerateArray()
            .Select(e => (e.GetProperty("type").GetString()!, e.GetProperty("count").GetInt32())).ToList();

    [Fact]
    public async Task With_no_season_asked_for_it_is_the_current_seasons_draft()
    {
        var stats = await StatsAsync("");

        Assert.Equal(_currentId, stats.GetProperty("leagueId").GetInt32());
        Assert.Equal(2, stats.GetProperty("totalPicks").GetInt32());
        Assert.Equal(["Snorlax", "Pikachu"], Names(stats, "instantPicks"));
        Assert.Equal(["Mew", "Gengar"], Names(stats, "mostRejected"));
        Assert.False(Row(stats, "mostRejected", "Gengar").GetProperty("drafted").GetBoolean());
        Assert.Empty(Names(stats, "putMeInCoach"));
        Assert.Equal(["Abra", "Ditto"], Names(stats, "undraftables"));
        Assert.True(Row(stats, "instantPicks", "Pikachu").GetProperty("mine").GetBoolean());
    }

    [Fact]
    public async Task A_past_season_shows_only_its_own_draft()
    {
        var stats = await StatsAsync($"?season={_pastId}");

        Assert.Equal(_pastId, stats.GetProperty("leagueId").GetInt32());
        Assert.Equal(3, stats.GetProperty("totalPicks").GetInt32());
        Assert.Equal(["Gengar", "Pikachu", "Zapdos"], Names(stats, "instantPicks"));
        Assert.Equal(["Snorlax", "Eevee"], Names(stats, "mostRejected"));
        Assert.Equal(2, Row(stats, "mostRejected", "Snorlax").GetProperty("rejections").GetInt32());
        Assert.Empty(Names(stats, "putMeInCoach"));
        Assert.Equal(["Mew"], Names(stats, "undraftables"));
        var pikachu = Row(stats, "instantPicks", "Pikachu");
        Assert.Equal(OldCoach, pikachu.GetProperty("trainer").GetString());
        Assert.Equal("C", pikachu.GetProperty("tier").GetString());
        Assert.False(pikachu.GetProperty("mine").GetBoolean());
        Assert.Equal([("Water", 1)], Tera(stats, "mostPicked"));
        Assert.Equal([("Fire", 1), ("Ice", 1)], Tera(stats, "mostRejected"));
    }

    [Fact]
    public async Task A_drafted_row_carries_its_drafters_coach_and_season_and_an_undrafted_one_neither()
    {
        var past = await StatsAsync($"?season={_pastId}");
        var all = await StatsAsync($"?season={AllSeasons}");

        var pastPikachu = Row(past, "instantPicks", "Pikachu");
        Assert.Equal("old-coach", pastPikachu.GetProperty("coachId").GetString());
        Assert.Equal(_pastId, pastPikachu.GetProperty("leagueId").GetInt32());
        var latestPikachu = Row(all, "instantPicks", "Pikachu");
        Assert.Equal(Me, latestPikachu.GetProperty("coachId").GetString());
        Assert.Equal(_currentId, latestPikachu.GetProperty("leagueId").GetInt32());
        var abra = Row(all, "undraftables", "Abra");
        Assert.Equal(JsonValueKind.Null, abra.GetProperty("coachId").ValueKind);
        Assert.Equal(JsonValueKind.Null, abra.GetProperty("leagueId").ValueKind);
    }

    [Fact]
    public async Task The_league_route_gives_the_same_answer_as_its_season()
    {
        var client = await _factory.SignedInAsAsync(Me);

        var byLeague = await client.GetStringAsync($"/api/leagues/{_pastId}/draft-stats");
        var bySeason = await client.GetStringAsync($"/api/draft-stats?season={_pastId}");

        Assert.Equal(byLeague, bySeason);
    }

    [Fact]
    public async Task All_seasons_add_up_and_order_by_season_before_place_in_the_draft()
    {
        var stats = await StatsAsync($"?season={AllSeasons}");

        Assert.Equal(_currentId, stats.GetProperty("leagueId").GetInt32());
        Assert.Equal(5, stats.GetProperty("totalPicks").GetInt32());
        Assert.Equal(["Pikachu", "Gengar", "Zapdos", "Snorlax"], Names(stats, "instantPicks"));
        Assert.Equal(["Snorlax", "Eevee", "Mew", "Gengar"], Names(stats, "mostRejected"));
        Assert.Empty(Names(stats, "putMeInCoach"));
        Assert.Equal(["Abra", "Ditto"], Names(stats, "undraftables"));
    }

    [Fact]
    public async Task Across_seasons_a_mon_is_one_row_with_its_latest_seasons_drafter_and_tier()
    {
        var stats = await StatsAsync($"?season={AllSeasons}");

        var pikachu = Row(stats, "instantPicks", "Pikachu");
        Assert.Equal(MyName, pikachu.GetProperty("trainer").GetString());
        Assert.Equal("B", pikachu.GetProperty("tier").GetString());
        Assert.True(pikachu.GetProperty("mine").GetBoolean());
        var snorlax = Row(stats, "mostRejected", "Snorlax");
        Assert.True(snorlax.GetProperty("drafted").GetBoolean());
        Assert.Equal(NewCoach, snorlax.GetProperty("trainer").GetString());
        Assert.Equal(2, snorlax.GetProperty("rejections").GetInt32());
    }

    [Fact]
    public async Task Across_seasons_tera_counts_are_sums()
    {
        var stats = await StatsAsync($"?season={AllSeasons}");

        Assert.Equal([("Fire", 1), ("Water", 1)], Tera(stats, "mostPicked"));
        Assert.Equal([("Fire", 1), ("Ice", 1)], Tera(stats, "mostRejected"));
        var rates = stats.GetProperty("tera").GetProperty("pickRate").EnumerateArray()
            .ToDictionary(e => e.GetProperty("type").GetString()!, e => e.GetProperty("rate").GetDouble());
        Assert.Equal(1.0, rates["Water"]);
        Assert.Equal(0.5, rates["Fire"]);
        Assert.Equal(0.0, rates["Ice"]);
    }

    [Fact]
    public async Task An_unknown_season_is_not_found()
    {
        var client = await _factory.SignedInAsAsync(Me);

        var res = await client.GetAsync($"/api/draft-stats?season={UnknownSeason}");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Across_seasons_an_instant_pick_counts_each_season_it_went_unrejected()
    {
        var stats = await StatsAsync($"?season={AllSeasons}");

        Assert.Equal(2, Row(stats, "instantPicks", "Pikachu").GetProperty("times").GetInt32());
        Assert.Equal(1, Row(stats, "instantPicks", "Snorlax").GetProperty("times").GetInt32());
    }

    [Fact]
    public async Task Put_me_in_coach_counts_only_rejections_from_seasons_the_mon_was_drafted()
    {
        const int UndraftedSeasonRejections = 2;
        const int DraftedSeasonRejections = 3;
        const string Mon = "Ditto";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var pastDraft = await db.Drafts.SingleAsync(d => d.LeagueId == _pastId);
            var currentDraft = await db.Drafts.SingleAsync(d => d.LeagueId == _currentId);
            var oldTeam = await db.Teams.SingleAsync(t => t.LeagueId == _pastId);
            var myTeam = await db.Teams.SingleAsync(t => t.LeagueId == _currentId && t.CoachId == Me);
            var ditto = await db.Pokemon.SingleAsync(p => p.LeagueId == _currentId && p.Name == Mon);
            var passedDitto = Options(Passed(ditto));
            for (var i = 0; i < UndraftedSeasonRejections; i++)
                db.DraftSkips.Add(new DraftSkip { DraftId = pastDraft.Id, TeamId = oldTeam.Id, AfterPickNumber = 2, OtherOptions = passedDitto });
            for (var i = 0; i < DraftedSeasonRejections; i++)
                db.DraftSkips.Add(new DraftSkip { DraftId = currentDraft.Id, TeamId = myTeam.Id, AfterPickNumber = 2, OtherOptions = passedDitto });
            db.Picks.Add(Picked(currentDraft, myTeam, 3, ditto, null));
            await db.SaveChangesAsync();
        }

        var all = await StatsAsync($"?season={AllSeasons}");
        var current = await StatsAsync($"?season={_currentId}");
        var past = await StatsAsync($"?season={_pastId}");

        Assert.Equal(DraftedSeasonRejections, Row(all, "putMeInCoach", Mon).GetProperty("rejections").GetInt32());
        Assert.Equal(DraftedSeasonRejections, Row(current, "putMeInCoach", Mon).GetProperty("rejections").GetInt32());
        Assert.DoesNotContain(Mon, Names(past, "putMeInCoach"));
        Assert.Equal(UndraftedSeasonRejections + DraftedSeasonRejections, Row(all, "mostRejected", Mon).GetProperty("rejections").GetInt32());
    }

    [Fact]
    public async Task A_swapped_in_mon_is_not_a_draft_pick()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var draft = await db.Drafts.SingleAsync(d => d.LeagueId == _pastId);
            var team = await db.Teams.SingleAsync(t => t.LeagueId == _pastId);
            var mew = await db.Pokemon.SingleAsync(p => p.LeagueId == _pastId && p.Name == "Mew");
            db.Picks.Add(new Pick
            {
                DraftId = draft.Id, TeamId = team.Id, PickNumber = 4, PokemonEntry = mew, Tier = mew.Tier, WasReroll = true,
            });
            await db.SaveChangesAsync();
        }

        var stats = await StatsAsync($"?season={_pastId}");

        Assert.Equal(3, stats.GetProperty("totalPicks").GetInt32());
        Assert.DoesNotContain("Mew", Names(stats, "instantPicks"));
    }

    [Fact]
    public async Task An_auto_skips_passed_options_are_not_rejections()
    {
        foreach (var query in new[] { $"?season={_pastId}", $"?season={AllSeasons}" })
        {
            var stats = await StatsAsync(query);

            Assert.Contains(AutoSkipped, Names(stats, "instantPicks"));
            Assert.DoesNotContain(Tera(stats, "mostRejected"), t => t.Type is AutoSkippedTera or "Ghost");
        }
        Assert.DoesNotContain("Mew", Names(await StatsAsync($"?season={_pastId}"), "mostRejected"));
        Assert.Equal(1, Row(await StatsAsync($"?season={AllSeasons}"), "mostRejected", "Mew").GetProperty("rejections").GetInt32());
    }

    [Fact]
    public async Task A_coachs_own_skip_still_adds_rejections_and_tera_rejections()
    {
        var stats = await StatsAsync($"?season={_pastId}");

        Assert.Equal(2, Row(stats, "mostRejected", "Snorlax").GetProperty("rejections").GetInt32());
        Assert.Contains(("Ice", 1), Tera(stats, "mostRejected"));
    }

    [Fact]
    public async Task A_snapshot_restore_keeps_an_auto_skip_out_of_the_rejections()
    {
        const string PassedMon = "Abra";
        const string PassedTera = "Dark";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var draft = await db.Drafts.SingleAsync(d => d.LeagueId == _currentId);
            var team = await db.Teams.SingleAsync(t => t.LeagueId == _currentId && t.CoachId == Me);
            var abra = await db.Pokemon.SingleAsync(p => p.LeagueId == _currentId && p.Name == PassedMon);
            db.DraftSkips.Add(new DraftSkip
            {
                DraftId = draft.Id, TeamId = team.Id, AfterPickNumber = 2, WasAuto = true,
                OtherOptions = Options(Passed(abra, PassedTera)),
            });
            await db.SaveChangesAsync();
        }
        var admin = await _factory.SignedInAsAsync("admin", admin: true);

        var snap = await admin.GetFromJsonAsync<JsonElement>($"/api/leagues/{_currentId}/snapshot");
        Assert.Contains(snap.GetProperty("skips").EnumerateArray(), s => s.GetProperty("wasAuto").GetBoolean());
        (await admin.PostAsJsonAsync($"/api/leagues/{_currentId}/snapshot", snap)).EnsureSuccessStatusCode();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.DraftSkips.CountAsync(s => s.Draft.LeagueId == _currentId && s.WasAuto && s.OtherOptions != null));
        }
        var stats = await StatsAsync($"?season={_currentId}");
        Assert.Equal(["Mew", "Gengar"], Names(stats, "mostRejected"));
        Assert.DoesNotContain(Tera(stats, "mostRejected"), t => t.Type == PassedTera);
    }
}
