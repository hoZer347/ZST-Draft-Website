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
/// Seasons are leagues, the newest one current: the season list, starting the next
/// season, the endpoints that follow the current one, and the Stats page's season
/// and playoff filters. Fresh DB per test.
/// </summary>
public class SeasonsTests : DraftScenarioBase
{
    private const string Coach = "alice";
    private const string Rival = "bob";
    private const string OldSeason = "ZST 4";
    private const string NewSeason = "ZST 5";
    private const string ImportedSeason = "ZST 1";
    private static readonly TimeSpan ImportedSeasonAge = TimeSpan.FromDays(700);

    // Alice (Pikachu, p1=home) beats Bob (Gengar) over two turns.
    private const string Log = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu, M|item
        |poke|p2|Gengar, M|item
        |start
        |switch|p1a: Pikachu|Pikachu, M|100/100
        |switch|p2a: Gengar|Gengar, M|100/100
        |turn|1
        |move|p1a: Pikachu|Thunderbolt|p2a: Gengar
        |-damage|p2a: Gengar|50/100
        |turn|2
        |move|p1a: Pikachu|Thunderbolt|p2a: Gengar
        |-damage|p2a: Gengar|0 fnt
        |faint|p2a: Gengar
        |win|Alice
        """;

    private const int LogTurns = 2;

    // Alice leads an undrafted Ditto and brings Pikachu in on turn 2.
    private const string LateLog = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Ditto|item
        |poke|p1|Pikachu, M|item
        |poke|p2|Gengar, M|item
        |start
        |switch|p1a: Ditto|Ditto|100/100
        |switch|p2a: Gengar|Gengar, M|100/100
        |turn|1
        |upkeep
        |turn|2
        |switch|p1a: Pikachu|Pikachu, M|100/100
        |upkeep
        |turn|3
        |move|p1a: Pikachu|Thunderbolt|p2a: Gengar
        |-damage|p2a: Gengar|0 fnt
        |faint|p2a: Gengar
        |win|Alice
        """;

    private const int LateStartTurn = 2;

    private sealed record Seeded(int LeagueId, Team Home, Team Away, Pick Pikachu, Pick Gengar);

    /// <summary>A league with Alice's Pikachu against Bob's Gengar, newest of all unless it started earlier.</summary>
    private static async Task<Seeded> SeedLeagueAsync(
        AppDbContext db,
        string name,
        Tier pikachuTier = Tier.C,
        DateTimeOffset? startedAt = null)
    {
        var league = new League { Name = name, OwnerId = "owner" };
        if (startedAt is { } started) league.CreatedAt = started;
        db.Leagues.Add(league);
        await db.SaveChangesAsync();

        var home = new Team { LeagueId = league.Id, Name = $"Alice {name}", CoachName = "Alice", CoachId = Coach };
        var away = new Team { LeagueId = league.Id, Name = $"Bob {name}", CoachName = "Bob", CoachId = Rival };
        var draft = new Draft { LeagueId = league.Id, State = DraftState.Complete };
        db.AddRange(home, away, draft);
        await db.SaveChangesAsync();

        Pick MakePick(Team team, string mon, Tier tier, int number)
        {
            var entry = new PokemonEntry { LeagueId = league.Id, Name = mon, Tier = tier, Sprite = mon.ToLowerInvariant(), DraftedByTeamId = team.Id };
            db.Pokemon.Add(entry);
            var pick = new Pick { DraftId = draft.Id, PickNumber = number, TeamId = team.Id, PokemonEntry = entry, Tier = tier };
            db.Picks.Add(pick);
            return pick;
        }

        var pikachu = MakePick(home, "Pikachu", pikachuTier, 1);
        var gengar = MakePick(away, "Gengar", Tier.C, 2);
        await db.SaveChangesAsync();
        return new(league.Id, home, away, pikachu, gengar);
    }

    /// <summary>Records one Alice-beats-Bob game through the real recorder.</summary>
    private static async Task PlayAsync(
        AppDbContext db,
        MatchStatsRecorder recorder,
        Seeded s,
        int? playoffRound = null,
        string log = Log)
    {
        var match = new Match
        {
            LeagueId = s.LeagueId, Week = 1, PlayoffRound = playoffRound, PlayoffSlot = playoffRound is null ? null : 0,
            HomeTeam = s.Home, AwayTeam = s.Away, Result = MatchResult.HomeWin, ReplayLog = log, ReplayHomeSide = "p1",
        };
        db.Matches.Add(match);
        await db.SaveChangesAsync();
        await recorder.ApplyAsync(match, "p1", log, MatchResult.HomeWin, +1, default);
        await db.SaveChangesAsync();
    }

    private static JsonElement PikachuRow(JsonElement rows) =>
        rows.EnumerateArray().Single(r => r.GetProperty("pokemon").GetString() == "Pikachu");

    [Fact]
    public async Task Stats_show_the_current_season_by_default_a_past_one_by_id_and_every_season_side_by_side()
    {
        int oldId, currentId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var old = await SeedLeagueAsync(db, OldSeason, Tier.C);
            await PlayAsync(db, recorder, old);
            await PlayAsync(db, recorder, old);
            var current = await SeedLeagueAsync(db, NewSeason, Tier.S);
            await PlayAsync(db, recorder, current);
            (oldId, currentId) = (old.LeagueId, current.LeagueId);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var now = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats"));
        Assert.Equal(1, Int(now, "gp"));
        Assert.Equal("S", Str(now, "tier"));
        Assert.Equal($"Alice {NewSeason}", Str(now, "team"));
        Assert.Equal((currentId, NewSeason), (Int(now, "seasonId"), Str(now, "season")));

        var past = PikachuRow(await client.GetFromJsonAsync<JsonElement>($"/api/stats?season={oldId}"));
        Assert.Equal(2, Int(past, "gp"));
        Assert.Equal(2, Int(past, "k"));
        Assert.Equal("C", Str(past, "tier"));
        Assert.Equal((oldId, OldSeason), (Int(past, "seasonId"), Str(past, "season")));

        var all = (await client.GetFromJsonAsync<JsonElement>("/api/stats?season=all")).EnumerateArray().ToList();
        Assert.Equal(4, all.Count);
        var pikachus = all.Where(r => Str(r, "pokemon") == "Pikachu").ToDictionary(r => Str(r, "season")!);
        var then = pikachus[OldSeason];
        Assert.Equal((oldId, 2, 2, 2, 2 * LogTurns), (Int(then, "seasonId"), Int(then, "gp"), Int(then, "k"), Int(then, "w"), Int(then, "teamTurns")));
        Assert.Equal(("C", $"Alice {OldSeason}"), (Str(then, "tier"), Str(then, "team")));
        var latest = pikachus[NewSeason];
        Assert.Equal((currentId, 1, 1, 1, LogTurns), (Int(latest, "seasonId"), Int(latest, "gp"), Int(latest, "k"), Int(latest, "w"), Int(latest, "teamTurns")));
        Assert.Equal(("S", $"Alice {NewSeason}"), (Str(latest, "tier"), Str(latest, "team")));
        Assert.All(pikachus.Values, row => Assert.True(row.GetProperty("mine").GetBoolean()));
        Assert.All(pikachus.Values, row => Assert.Equal(Coach, Str(row, "coachId")));
    }

    [Fact]
    public async Task Start_turns_sum_over_the_games_a_mon_entered_and_leaving_playoffs_out_drops_theirs()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var s = await SeedLeagueAsync(db, NewSeason);
            await PlayAsync(db, recorder, s);
            await PlayAsync(db, recorder, s, log: LateLog);
            await PlayAsync(db, recorder, s, playoffRound: 1, log: LateLog);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var with = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats"));
        Assert.Equal((1 + 2 * LateStartTurn, 3), (Int(with, "startTurnTotal"), Int(with, "startTurnGames")));

        var without = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats?playoffs=false"));
        Assert.Equal((1 + LateStartTurn, 2), (Int(without, "startTurnTotal"), Int(without, "startTurnGames")));
    }

    [Fact]
    public async Task Recomputing_stats_backfills_start_turns_recorded_before_they_were_kept()
    {
        int leagueId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var s = await SeedLeagueAsync(db, NewSeason);
            await PlayAsync(db, recorder, s, log: LateLog);
            await PlayAsync(db, recorder, s, playoffRound: 1, log: LateLog);
            foreach (MonStatTotals stat in await db.PokemonStats.ToListAsync())
                (stat.StartTurnTotal, stat.StartTurnGames) = (0, 0);
            foreach (MonStatTotals stat in await db.PlayoffStats.ToListAsync())
                (stat.StartTurnTotal, stat.StartTurnGames) = (0, 0);
            await db.SaveChangesAsync();
            leagueId = s.LeagueId;
        }
        var admin = await Factory.SignedInAsAsync("admin", admin: true);

        (await admin.PostAsync($"/api/admin/leagues/{leagueId}/recompute-stats", null)).EnsureSuccessStatusCode();

        var client = await Factory.SignedInAsAsync(Coach);
        var row = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats"));
        Assert.Equal((2 * LateStartTurn, 2), (Int(row, "startTurnTotal"), Int(row, "startTurnGames")));
        var regular = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats?playoffs=false"));
        Assert.Equal((LateStartTurn, 1), (Int(regular, "startTurnTotal"), Int(regular, "startTurnGames")));
    }

    [Fact]
    public async Task An_unknown_season_is_not_found()
    {
        var client = await Factory.SignedInAsAsync(Coach);

        var res = await client.GetAsync("/api/stats?season=99999");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Leaving_playoffs_out_drops_the_playoff_games_and_their_turns()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var s = await SeedLeagueAsync(db, NewSeason);
            await PlayAsync(db, recorder, s);
            await PlayAsync(db, recorder, s, playoffRound: 1);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var with = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats"));
        Assert.Equal(2, Int(with, "gp"));
        Assert.Equal(2, Int(with, "k"));
        Assert.Equal(2 * LogTurns, Int(with, "teamTurns"));

        var without = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats?playoffs=false"));
        Assert.Equal(1, Int(without, "gp"));
        Assert.Equal(1, Int(without, "k"));
        Assert.Equal(1, Int(without, "w"));
        Assert.Equal(LogTurns, Int(without, "teamTurns"));
        Assert.Equal(LogTurns, Int(without, "playedTurns"));
        Assert.Equal(Int(with, "dealtDirect") / 2.0, without.GetProperty("dealtDirect").GetDouble());
    }

    [Fact]
    public async Task Leaving_the_regular_season_out_keeps_only_the_playoff_games_and_their_turns()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var s = await SeedLeagueAsync(db, NewSeason);
            await PlayAsync(db, recorder, s);
            await PlayAsync(db, recorder, s, playoffRound: 1);
            await PlayAsync(db, recorder, s, playoffRound: 1);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var playoffs = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats?regular=false"));

        Assert.Equal(2, Int(playoffs, "gp"));
        Assert.Equal(2, Int(playoffs, "k"));
        Assert.Equal(2, Int(playoffs, "w"));
        Assert.Equal(2 * LogTurns, Int(playoffs, "teamTurns"));
        Assert.Equal(2 * LogTurns, Int(playoffs, "playedTurns"));
    }

    [Fact]
    public async Task A_mon_that_only_played_the_regular_season_is_left_off_without_it()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var s = await SeedLeagueAsync(db, NewSeason);
            await PlayAsync(db, recorder, s);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var rows = await client.GetFromJsonAsync<JsonElement>("/api/stats?regular=false");

        Assert.Equal(0, rows.GetArrayLength());
    }

    [Fact]
    public async Task Leaving_both_the_regular_season_and_playoffs_out_lists_nothing()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var s = await SeedLeagueAsync(db, NewSeason);
            await PlayAsync(db, recorder, s);
            await PlayAsync(db, recorder, s, playoffRound: 1);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var rows = await client.GetFromJsonAsync<JsonElement>("/api/stats?regular=false&playoffs=false");

        Assert.Equal(0, rows.GetArrayLength());
    }

    [Fact]
    public async Task A_mon_that_only_played_playoffs_is_left_off_without_them()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var s = await SeedLeagueAsync(db, NewSeason);
            await PlayAsync(db, recorder, s, playoffRound: 1);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var rows = await client.GetFromJsonAsync<JsonElement>("/api/stats?playoffs=false");

        Assert.Equal(0, rows.GetArrayLength());
    }

    [Fact]
    public async Task Backing_out_a_playoff_game_clears_its_playoff_share()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
        var s = await SeedLeagueAsync(db, NewSeason);
        await PlayAsync(db, recorder, s, playoffRound: 1);
        var match = await db.Matches.SingleAsync(m => m.LeagueId == s.LeagueId);

        await recorder.ApplyAsync(match, "p1", Log, MatchResult.HomeWin, -1, default);
        await db.SaveChangesAsync();

        var share = await db.PlayoffStats.SingleAsync(p => p.PickId == s.Pikachu.Id);
        Assert.Equal(0, share.GamesPlayed);
        Assert.Equal(0, share.Kills);
        Assert.Equal(0, s.Home.PlayoffBattleTurns);
        Assert.Equal(0, s.Home.BattleTurns);
    }

    [Fact]
    public async Task A_regular_season_game_leaves_no_playoff_share()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
        var s = await SeedLeagueAsync(db, NewSeason);

        await PlayAsync(db, recorder, s);

        Assert.False(await db.PlayoffStats.AnyAsync());
        Assert.Equal(0, s.Home.PlayoffBattleTurns);
        Assert.Equal(LogTurns, s.Home.BattleTurns);
    }

    [Fact]
    public async Task Seasons_list_newest_first_with_only_the_newest_current()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SeedLeagueAsync(db, OldSeason);
            await SeedLeagueAsync(db, NewSeason);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var seasons = (await client.GetFromJsonAsync<JsonElement>("/api/seasons")).EnumerateArray().ToList();

        Assert.Equal(NewSeason, Str(seasons[0], "name"));
        Assert.Equal(OldSeason, Str(seasons[1], "name"));
        Assert.True(seasons[0].GetProperty("current").GetBoolean());
        Assert.All(seasons.Skip(1), s => Assert.False(s.GetProperty("current").GetBoolean()));
        var ids = seasons.Select(s => Int(s, "id")).ToList();
        Assert.Equal(ids.OrderByDescending(i => i), ids);
    }

    /// <summary>The current season, then a season that started long before it but was added after it.</summary>
    private static async Task<(Seeded Current, Seeded Imported)> SeedCurrentThenImportedAsync(AppDbContext db)
    {
        var current = await SeedLeagueAsync(db, NewSeason, Tier.S);
        var imported = await SeedLeagueAsync(db, ImportedSeason, Tier.C, DateTimeOffset.UtcNow - ImportedSeasonAge);
        Assert.True(imported.LeagueId > current.LeagueId);
        return (current, imported);
    }

    [Fact]
    public async Task A_past_season_added_later_is_listed_as_history_not_as_current()
    {
        int currentId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            currentId = (await SeedCurrentThenImportedAsync(db)).Current.LeagueId;
            Assert.Equal(currentId, await Seasons.CurrentIdAsync(db));
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var seasons = (await client.GetFromJsonAsync<JsonElement>("/api/seasons")).EnumerateArray().ToList();

        Assert.Equal(NewSeason, Str(seasons[0], "name"));
        Assert.True(seasons[0].GetProperty("current").GetBoolean());
        var imported = seasons.Single(s => Str(s, "name") == ImportedSeason);
        Assert.False(imported.GetProperty("current").GetBoolean());
        Assert.Equal(ImportedSeason, Str(seasons[^1], "name"));
        var drafts = await client.GetFromJsonAsync<JsonElement>("/api/drafts");
        Assert.Equal(currentId, Int(drafts[0], "leagueId"));
    }

    [Fact]
    public async Task The_pool_team_and_stats_stay_on_the_current_season_after_a_past_one_is_added()
    {
        int currentTeamId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var (current, imported) = await SeedCurrentThenImportedAsync(db);
            db.Pokemon.Add(new PokemonEntry { LeagueId = current.LeagueId, Name = "Eevee", Tier = Tier.B });
            db.Pokemon.Add(new PokemonEntry { LeagueId = imported.LeagueId, Name = "Snorlax", Tier = Tier.B });
            await db.SaveChangesAsync();
            await PlayAsync(db, recorder, current);
            await PlayAsync(db, recorder, imported);
            await PlayAsync(db, recorder, imported);
            currentTeamId = current.Home.Id;
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var pool = (await client.GetFromJsonAsync<JsonElement>("/api/pool")).EnumerateArray()
            .Select(p => Str(p, "name")).ToList();
        Assert.Equal(["Eevee", "Gengar", "Pikachu"], pool.Order());
        var team = await client.GetFromJsonAsync<JsonElement>($"/api/players/{Coach}/team");
        Assert.Equal(currentTeamId, Int(team, "teamId"));
        var now = PikachuRow(await client.GetFromJsonAsync<JsonElement>("/api/stats"));
        Assert.Equal(1, Int(now, "gp"));
        Assert.Equal("S", Str(now, "tier"));
    }

    [Fact]
    public async Task A_past_seasons_team_and_coaches_are_its_own()
    {
        Seeded current, imported;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (current, imported) = await SeedCurrentThenImportedAsync(db);
            db.Teams.Add(new Team { LeagueId = imported.LeagueId, Name = "Carol", CoachName = "carol", CoachId = "carol" });
            await db.SaveChangesAsync();
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var then = await client.GetFromJsonAsync<JsonElement>($"/api/players/{Coach}/team?season={imported.LeagueId}");
        var now = await client.GetFromJsonAsync<JsonElement>($"/api/players/{Coach}/team");
        Assert.Equal((imported.Home.Id, current.Home.Id), (Int(then, "teamId"), Int(now, "teamId")));

        var past = (await client.GetFromJsonAsync<JsonElement>($"/api/teams?season={imported.LeagueId}")).EnumerateArray()
            .Select(t => (Str(t, "discordId"), Str(t, "username"))).ToList();
        Assert.Equal([(Coach, "Alice"), (Rival, "Bob"), ("carol", "carol")], past);
        var live = (await client.GetFromJsonAsync<JsonElement>("/api/teams")).EnumerateArray()
            .Select(t => Str(t, "discordId")).ToList();
        Assert.Equal([Coach, Rival], live);
    }

    [Fact]
    public async Task An_unknown_season_has_no_team_or_coaches()
    {
        using (var scope = Factory.Services.CreateScope())
            await SeedLeagueAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), NewSeason);
        var client = await Factory.SignedInAsAsync(Coach);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/players/{Coach}/team?season=999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/teams?season=999")).StatusCode);
    }

    [Fact]
    public async Task The_coach_list_needs_a_sign_in()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Factory.CreateClient().GetAsync("/api/teams")).StatusCode);
    }

    [Fact]
    public async Task A_past_seasons_pool_keeps_its_own_tiers_and_owners()
    {
        int importedId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (current, imported) = await SeedCurrentThenImportedAsync(db);
            db.Pokemon.Add(new PokemonEntry { LeagueId = current.LeagueId, Name = "Eevee", Tier = Tier.B });
            db.Pokemon.Add(new PokemonEntry { LeagueId = imported.LeagueId, Name = "Snorlax", Tier = Tier.A });
            await db.SaveChangesAsync();
            importedId = imported.LeagueId;
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var pool = (await client.GetFromJsonAsync<JsonElement>($"/api/pool?season={importedId}")).EnumerateArray().ToList();

        Assert.Equal(["Gengar", "Pikachu", "Snorlax"], pool.Select(p => Str(p, "name")).Order());
        var pikachu = pool.Single(p => Str(p, "name") == "Pikachu");
        Assert.Equal("C", Str(pikachu, "tier"));
        Assert.Equal("Alice", Str(pikachu, "owner"));
        var snorlax = pool.Single(p => Str(p, "name") == "Snorlax");
        Assert.Equal("A", Str(snorlax, "tier"));
        Assert.False(snorlax.GetProperty("drafted").GetBoolean());
    }

    [Fact]
    public async Task The_current_seasons_id_names_the_same_pool_as_no_season()
    {
        int currentId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            currentId = (await SeedCurrentThenImportedAsync(db)).Current.LeagueId;
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var byDefault = await client.GetStringAsync("/api/pool");
        var byId = await client.GetStringAsync($"/api/pool?season={currentId}");

        Assert.Equal(byDefault, byId);
        Assert.Contains("\"tier\":\"S\"", byId);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("999999")]
    [InlineData("ZST")]
    public async Task A_pool_for_no_single_season_is_not_found(string season)
    {
        var client = await Factory.SignedInAsAsync(Coach);

        var res = await client.GetAsync($"/api/pool?season={season}");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Under_every_season_a_past_season_added_later_keeps_its_own_rows_tier_and_team()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var (current, imported) = await SeedCurrentThenImportedAsync(db);
            await PlayAsync(db, recorder, current);
            await PlayAsync(db, recorder, imported);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var pikachus = (await client.GetFromJsonAsync<JsonElement>("/api/stats?season=all")).EnumerateArray()
            .Where(r => Str(r, "pokemon") == "Pikachu").ToDictionary(r => Str(r, "season")!);

        Assert.Equal([ImportedSeason, NewSeason], pikachus.Keys.Order());
        var past = pikachus[ImportedSeason];
        Assert.Equal((1, "C", $"Alice {ImportedSeason}"), (Int(past, "gp"), Str(past, "tier"), Str(past, "team")));
        var now = pikachus[NewSeason];
        Assert.Equal((1, "S", $"Alice {NewSeason}"), (Int(now, "gp"), Str(now, "tier"), Str(now, "team")));
    }

    [Fact]
    public async Task Leaving_playoffs_out_under_every_season_takes_each_seasons_own_playoff_games_off()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
            var (current, imported) = await SeedCurrentThenImportedAsync(db);
            await PlayAsync(db, recorder, current);
            await PlayAsync(db, recorder, current, playoffRound: 1);
            await PlayAsync(db, recorder, imported, playoffRound: 1);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var with = (await client.GetFromJsonAsync<JsonElement>("/api/stats?season=all")).EnumerateArray()
            .Where(r => Str(r, "pokemon") == "Pikachu").ToDictionary(r => Str(r, "season")!, r => Int(r, "gp"));
        var without = (await client.GetFromJsonAsync<JsonElement>("/api/stats?season=all&playoffs=false")).EnumerateArray()
            .Where(r => Str(r, "pokemon") == "Pikachu").ToDictionary(r => Str(r, "season")!, r => Int(r, "gp"));

        Assert.Equal((2, 1), (with[NewSeason], with[ImportedSeason]));
        Assert.Equal(1, without[NewSeason]);
        Assert.DoesNotContain(ImportedSeason, without.Keys);
    }

    [Fact]
    public async Task The_next_season_copies_the_current_one_not_a_past_one_added_later()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (_, imported) = await SeedCurrentThenImportedAsync(db);
            db.Pokemon.Add(new PokemonEntry { LeagueId = imported.LeagueId, Name = "Snorlax", Tier = Tier.B });
            var league = await db.Leagues.SingleAsync(l => l.Id == imported.LeagueId);
            league.SeasonWeeks = 3;
            await db.SaveChangesAsync();
        }
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.PostAsJsonAsync("/api/admin/seasons", new { name = "ZST 6" });

        res.EnsureSuccessStatusCode();
        var created = await res.Content.ReadFromJsonAsync<JsonElement>();
        using var check = Factory.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<AppDbContext>();
        var next = await cdb.Leagues.Include(l => l.Pool).SingleAsync(l => l.Id == Int(created, "id"));
        Assert.Equal(League.DefaultSeasonWeeks, next.SeasonWeeks);
        Assert.Equal(["Gengar", "Pikachu"], next.Pool.Select(p => p.Name).Order());
        Assert.Equal(next.Id, await Seasons.CurrentIdAsync(cdb));
    }

    [Fact]
    public async Task A_reported_battle_goes_to_the_current_season_not_a_past_one_with_the_same_rosters()
    {
        int currentId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (current, imported) = await SeedCurrentThenImportedAsync(db);
            db.Matches.Add(new Match { LeagueId = current.LeagueId, Week = 1, HomeTeam = current.Home, AwayTeam = current.Away });
            db.Matches.Add(new Match { LeagueId = imported.LeagueId, Week = 1, HomeTeam = imported.Home, AwayTeam = imported.Away });
            await db.SaveChangesAsync();
            currentId = current.LeagueId;
        }

        using var report = Factory.Services.CreateScope();
        var scorer = report.ServiceProvider.GetRequiredService<ReplayScorer>();
        var result = await scorer.ReportAsync(Log);

        Assert.True(result.Ok, result.Reason);
        var rdb = report.ServiceProvider.GetRequiredService<AppDbContext>();
        var match = await rdb.Matches.SingleAsync(m => m.Id == result.MatchId);
        Assert.Equal(currentId, match.LeagueId);
    }

    [Fact]
    public async Task Drafts_list_the_current_season_first()
    {
        int currentId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SeedLeagueAsync(db, OldSeason);
            currentId = (await SeedLeagueAsync(db, NewSeason)).LeagueId;
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var drafts = await client.GetFromJsonAsync<JsonElement>("/api/drafts");

        Assert.Equal(currentId, Int(drafts[0], "leagueId"));
    }

    [Fact]
    public async Task The_pool_and_a_coachs_team_follow_the_current_season()
    {
        int currentTeamId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SeedLeagueAsync(db, OldSeason);
            var current = await SeedLeagueAsync(db, NewSeason);
            db.Pokemon.Add(new PokemonEntry { LeagueId = current.LeagueId, Name = "Eevee", Tier = Tier.B });
            await db.SaveChangesAsync();
            currentTeamId = current.Home.Id;
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var pool = (await client.GetFromJsonAsync<JsonElement>("/api/pool")).EnumerateArray()
            .Select(p => Str(p, "name")).ToList();
        Assert.Equal(["Eevee", "Gengar", "Pikachu"], pool.Order());

        var team = await client.GetFromJsonAsync<JsonElement>($"/api/players/{Coach}/team");
        Assert.Equal(currentTeamId, Int(team, "teamId"));
    }

    [Fact]
    public async Task Starting_a_season_copies_the_rules_settings_and_pool_undrafted()
    {
        int oldId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var old = await SeedLeagueAsync(db, OldSeason);
            var league = await db.Leagues.SingleAsync(l => l.Id == old.LeagueId);
            league.PickTimerSeconds = 90;
            league.SeasonWeeks = 7;
            db.TierRules.Add(new TierRule { LeagueId = league.Id, Tier = Tier.S, SlotsPerTeam = 2, OptionsOffered = 3 });
            await db.SaveChangesAsync();
            oldId = old.LeagueId;
        }
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.PostAsJsonAsync("/api/admin/seasons", new { name = $"  {NewSeason} " });

        res.EnsureSuccessStatusCode();
        var created = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(NewSeason, Str(created, "name"));
        Assert.True(created.GetProperty("current").GetBoolean());
        using var check = Factory.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<AppDbContext>();
        var next = await cdb.Leagues
            .Include(l => l.TierRules).Include(l => l.Pool).Include(l => l.Draft)
            .SingleAsync(l => l.Id == Int(created, "id"));
        Assert.True(next.Id > oldId);
        Assert.Equal(90, next.PickTimerSeconds);
        Assert.Equal(7, next.SeasonWeeks);
        Assert.Equal([(Tier.S, 2, 3)], next.TierRules.Select(r => (r.Tier, r.SlotsPerTeam, r.OptionsOffered)));
        Assert.Equal(["Gengar", "Pikachu"], next.Pool.Select(p => p.Name).Order());
        Assert.All(next.Pool, p => Assert.Null(p.DraftedByTeamId));
        Assert.Equal(DraftState.NotStarted, next.Draft!.State);
        Assert.Equal(next.Id, await Seasons.CurrentIdAsync(cdb));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(OldSeason)]
    public async Task A_season_needs_a_new_name(string name)
    {
        using (var scope = Factory.Services.CreateScope())
            await SeedLeagueAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), OldSeason);
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.PostAsJsonAsync("/api/admin/seasons", new { name });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task A_season_waits_for_the_current_draft_to_finish()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var s = await SeedLeagueAsync(db, OldSeason);
            var draft = await db.Drafts.SingleAsync(d => d.LeagueId == s.LeagueId);
            draft.State = DraftState.Running;
            await db.SaveChangesAsync();
        }
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.PostAsJsonAsync("/api/admin/seasons", new { name = NewSeason });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Finish the current draft first.", Str(body, "error"));
    }

    [Fact]
    public async Task Only_an_admin_starts_a_season()
    {
        var client = await Factory.SignedInAsAsync(Coach);

        var res = await client.PostAsJsonAsync("/api/admin/seasons", new { name = NewSeason });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    private static string DeletePath(int leagueId, string confirm) =>
        $"/api/admin/seasons/{leagueId}?confirm={Uri.EscapeDataString(confirm)}";

    private async Task<(Seeded Old, Seeded Current)> SeedTwoSeasonsAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Leagues.ExecuteDeleteAsync();
        var recorder = scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>();
        var old = await SeedLeagueAsync(db, OldSeason, startedAt: DateTimeOffset.UtcNow - ImportedSeasonAge);
        var current = await SeedLeagueAsync(db, NewSeason);
        db.TierRules.Add(new TierRule { LeagueId = old.LeagueId, Tier = Tier.C, SlotsPerTeam = 1, OptionsOffered = 2 });
        await db.SaveChangesAsync();
        await PlayAsync(db, recorder, old);
        await PlayAsync(db, recorder, current);
        return (old, current);
    }

    private async Task<int> LeagueCountAsync()
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Leagues.CountAsync();
    }

    [Fact]
    public async Task Deleting_a_season_removes_everything_in_it_keeps_the_rest_and_backs_the_database_up_first()
    {
        var (old, current) = await SeedTwoSeasonsAsync();
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.DeleteAsync(DeletePath(old.LeagueId, OldSeason));

        res.EnsureSuccessStatusCode();
        var backup = Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "backup")!;
        Assert.Equal(Path.Combine(Factory.DataDir, "backups"), Path.GetDirectoryName(backup));
        Assert.True(File.Exists(backup));
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var left = await db.Leagues.Select(l => l.Id).ToListAsync();
        Assert.DoesNotContain(old.LeagueId, left);
        Assert.Contains(current.LeagueId, left);
        Assert.False(await db.Teams.AnyAsync(t => t.LeagueId == old.LeagueId));
        Assert.False(await db.Pokemon.AnyAsync(p => p.LeagueId == old.LeagueId));
        Assert.False(await db.TierRules.AnyAsync(r => r.LeagueId == old.LeagueId));
        Assert.False(await db.Matches.AnyAsync(m => m.LeagueId == old.LeagueId));
        Assert.False(await db.Drafts.AnyAsync(d => d.LeagueId == old.LeagueId));
        Assert.False(await db.Picks.AnyAsync(p => p.Draft.LeagueId == old.LeagueId));
        Assert.Equal(2, await db.PokemonStats.CountAsync(st => st.Pick.Draft.LeagueId == current.LeagueId));
        Assert.Equal(1, await db.Matches.CountAsync(m => m.LeagueId == current.LeagueId));
    }

    [Fact]
    public async Task Deleting_the_current_season_makes_the_previous_one_current()
    {
        var (old, current) = await SeedTwoSeasonsAsync();
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        (await admin.DeleteAsync(DeletePath(current.LeagueId, NewSeason))).EnsureSuccessStatusCode();

        using var scope = Factory.Services.CreateScope();
        Assert.Equal(old.LeagueId, await Seasons.CurrentIdAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>()));
    }

    [Theory]
    [InlineData("ZST 5")]
    [InlineData("")]
    public async Task A_season_is_not_deleted_unless_its_name_is_typed(string confirm)
    {
        var (old, _) = await SeedTwoSeasonsAsync();
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.DeleteAsync(DeletePath(old.LeagueId, confirm));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(Seasons.ConfirmError, Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "error"));
        Assert.Equal(2, await LeagueCountAsync());
    }

    [Fact]
    public async Task The_only_season_cannot_be_deleted()
    {
        int leagueId;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Leagues.ExecuteDeleteAsync();
            leagueId = (await SeedLeagueAsync(db, OldSeason)).LeagueId;
        }
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.DeleteAsync(DeletePath(leagueId, OldSeason));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(Seasons.OnlySeasonError, Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "error"));
        Assert.Equal(1, await LeagueCountAsync());
    }

    [Theory]
    [InlineData(DraftState.Running)]
    [InlineData(DraftState.Paused)]
    public async Task A_season_whose_draft_is_under_way_cannot_be_deleted(DraftState state)
    {
        var (_, current) = await SeedTwoSeasonsAsync();
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var draft = await db.Drafts.SingleAsync(d => d.LeagueId == current.LeagueId);
            draft.State = state;
            await db.SaveChangesAsync();
        }
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.DeleteAsync(DeletePath(current.LeagueId, NewSeason));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(Seasons.DraftUnderWayError, Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "error"));
        Assert.Equal(2, await LeagueCountAsync());
    }

    [Fact]
    public async Task Only_an_admin_can_delete_a_season()
    {
        var (old, _) = await SeedTwoSeasonsAsync();
        var coach = await Factory.SignedInAsAsync(Coach);

        var res = await coach.DeleteAsync(DeletePath(old.LeagueId, OldSeason));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal(2, await LeagueCountAsync());
    }

    [Fact]
    public async Task Deleting_an_unknown_season_is_not_found()
    {
        await SeedTwoSeasonsAsync();
        var admin = await Factory.SignedInAsAsync("admin-1", admin: true);

        var res = await admin.DeleteAsync(DeletePath(int.MaxValue, OldSeason));

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}
