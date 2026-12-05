using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Match = DraftLeague.Web.Models.Match;

namespace DraftLeague.Web.Tests;

/// <summary>
/// Importing a past season from its folder: two teams, a four-pick draft with a skip,
/// one swap, a regular game from a replay, one from its declared result alone, and a
/// playoff game whose replay has the sides the other way round.
/// </summary>
public class SeasonImportTests : IAsyncLifetime
{
    private const string Slug = "old-season";
    private const string Name = "Old Season";
    private const string Alpha = "AAA";
    private const string Beta = "BBB";
    private const string AlphaCoach = "111";
    private const string BetaCoach = "222";
    private const string StandIn = "999";
    private const string StartedAt = "2020-01-01T00:00:00Z";
    private const string SwapAt = "2020-03-01T00:00:00Z";
    private const string FirstGameAt = "2020-02-01T10:00:00Z";
    private const string RegularReplay = "replays/regular-season/first.json";
    private const string PlayoffReplay = "replays/playoffs/second.json";

    // Alpha (p1) beats Beta: Gengar faints, nothing of Alpha's does.
    private const string AlphaWinsLog = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Snorlax|item
        |poke|p2|Gengar|item
        |poke|p2|Blissey|item
        |start
        |switch|p1a: Pikachu|Pikachu|100/100
        |switch|p2a: Gengar|Gengar|100/100
        |turn|1
        |move|p1a: Pikachu|Thunderbolt|p2a: Gengar
        |-damage|p2a: Gengar|0 fnt
        |faint|p2a: Gengar
        |win|Alice
        """;

    // After the swap, with Beta on p1: its Eevee knocks out Alpha's Pikachu.
    private const string BetaWinsLog = """
        |player|p1|Bob|1|
        |player|p2|Alice|2|
        |poke|p1|Eevee|item
        |poke|p1|Blissey|item
        |poke|p2|Pikachu|item
        |poke|p2|Snorlax|item
        |start
        |switch|p1a: Eevee|Eevee|100/100
        |switch|p2a: Pikachu|Pikachu|100/100
        |turn|1
        |move|p1a: Eevee|Tackle|p2a: Pikachu
        |-damage|p2a: Pikachu|0 fnt
        |faint|p2a: Pikachu
        |win|Bob
        """;

    private readonly DraftLeagueFactory _factory = new();
    private HttpClient _admin = null!;

    public async Task InitializeAsync() => _admin = await _factory.SignedInAsAsync("importer", admin: true);

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private static JsonObject Mon(string name, string tier, int dex) => new()
    {
        ["name"] = name, ["tier"] = tier, ["dex"] = dex, ["sprite"] = name.ToLowerInvariant(),
        ["hp"] = 1, ["atk"] = 2, ["def"] = 3, ["spAtk"] = 4, ["spDef"] = 5, ["speed"] = 6,
        ["type1"] = "Normal", ["type2"] = null, ["ability1"] = "Run Away", ["ability2"] = null, ["hiddenAbility"] = "Adaptability",
    };

    private static JsonObject Passed(string name, string? teraType = null) => new() { ["name"] = name, ["teraType"] = teraType };

    private static JsonObject Picked(int number, string team, string mon, string tier, string? tera, bool auto, params JsonNode[] passed) => new()
    {
        ["number"] = number, ["team"] = team, ["pokemon"] = mon, ["tier"] = tier, ["teraType"] = tera,
        ["madeAt"] = $"2020-01-0{number}T12:00:00Z", ["auto"] = auto, ["passed"] = new JsonArray(passed),
    };

    private static JsonObject Season() => new()
    {
        ["schema"] = 1, ["slug"] = Slug, ["name"] = Name, ["startedAt"] = StartedAt, ["weeks"] = 2,
        ["tierRules"] = new JsonArray(
            new JsonObject { ["tier"] = "S", ["slotsPerTeam"] = 1, ["optionsOffered"] = 3 },
            new JsonObject { ["tier"] = "C", ["slotsPerTeam"] = 1, ["optionsOffered"] = 7 }),
        ["pool"] = new JsonArray(
            Mon("Pikachu", "C", 25), Mon("Snorlax", "S", 143), Mon("Gengar", "C", 94), Mon("Blissey", "S", 242),
            Mon("Eevee", "C", 133), Mon("Mew", "S", 151), Mon("Ditto", "C", 132)),
        ["teams"] = new JsonArray(
            new JsonObject
            {
                ["key"] = Alpha, ["name"] = "Team Alpha", ["coachId"] = AlphaCoach, ["coachName"] = "alpha",
                ["playoffSeed"] = 1, ["skipsRemaining"] = 4,
            },
            new JsonObject
            {
                ["key"] = Beta, ["name"] = "Team Beta", ["coachId"] = BetaCoach, ["coachName"] = "beta",
                ["playoffSeed"] = 2, ["skipsRemaining"] = 5,
            }),
        ["draft"] = new JsonObject
        {
            ["slots"] = new JsonArray(Alpha, Beta, Beta, Alpha),
            ["picks"] = new JsonArray(
                Picked(1, Alpha, "Snorlax", "S", null, false, Passed("Mew")),
                Picked(2, Beta, "Blissey", "S", null, false),
                Picked(3, Beta, "Gengar", "C", "Ghost", false, Passed("Eevee", "Fire")),
                Picked(4, Alpha, "Pikachu", "C", "Electric", true)),
            ["skips"] = new JsonArray(new JsonObject
            {
                ["team"] = Alpha, ["afterPick"] = 2, ["madeAt"] = "2020-01-02T18:00:00Z", ["auto"] = false,
                ["passed"] = new JsonArray(Passed("Ditto", "Water")),
            }),
        },
        ["swaps"] = new JsonArray(new JsonObject
        {
            ["team"] = Beta, ["dropped"] = "Gengar", ["added"] = "Eevee", ["tier"] = "C", ["teraType"] = "Fire", ["at"] = SwapAt,
        }),
        ["matches"] = new JsonArray(
            new JsonObject
            {
                ["week"] = 1, ["playoffRound"] = null, ["playoffSlot"] = null, ["home"] = Alpha, ["away"] = Beta,
                ["result"] = "HomeWin", ["homeScore"] = 2, ["awayScore"] = 1, ["replay"] = RegularReplay,
                ["playedAt"] = FirstGameAt,
                ["homePlayer"] = new JsonObject { ["id"] = AlphaCoach, ["name"] = "Alice" },
                ["awayPlayer"] = new JsonObject { ["id"] = StandIn, ["name"] = "Bob" },
            },
            new JsonObject
            {
                ["week"] = 2, ["playoffRound"] = null, ["playoffSlot"] = null, ["home"] = Beta, ["away"] = Alpha,
                ["result"] = "AwayWin", ["homeScore"] = 0, ["awayScore"] = 2, ["replay"] = null, ["playedAt"] = null,
            },
            new JsonObject
            {
                ["week"] = 3, ["playoffRound"] = 1, ["playoffSlot"] = 0, ["home"] = Alpha, ["away"] = Beta,
                ["result"] = "AwayWin", ["homeScore"] = 1, ["awayScore"] = 2, ["replay"] = PlayoffReplay,
                ["playedAt"] = "2020-04-01T10:00:00Z",
            }),
    };

    private void WriteSeason(JsonObject season, string slug = Slug)
    {
        var dir = Path.Combine(_factory.HistoryDir, slug);
        foreach (var (path, log) in new[] { (RegularReplay, AlphaWinsLog), (PlayoffReplay, BetaWinsLog) })
        {
            var file = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, new JsonObject { ["id"] = Path.GetFileNameWithoutExtension(file), ["log"] = log }.ToJsonString());
        }
        File.WriteAllText(Path.Combine(dir, "season.json"), season.ToJsonString());
    }

    private Task<HttpResponseMessage> ImportAsync(string slug = Slug) =>
        _admin.PostAsync($"/api/admin/seasons/import/{slug}", null);

    private async Task<List<string>> ProblemsAsync(JsonObject season)
    {
        WriteSeason(season);
        var res = await ImportAsync();
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("problems").EnumerateArray().Select(p => p.GetString()!).ToList();
    }

    private async Task<T> InDbAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        using var scope = _factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<League?> ImportedLeagueAsync() => InDbAsync(db => db.Leagues
        .Include(l => l.Teams).Include(l => l.Draft).FirstOrDefaultAsync(l => l.Name == Name));

    [Fact]
    public async Task Importing_builds_the_league_its_teams_and_its_draft()
    {
        WriteSeason(Season());

        var res = await ImportAsync();

        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((2, 4, 1, 1, 3, 2), (
            body.GetProperty("teams").GetInt32(), body.GetProperty("picks").GetInt32(), body.GetProperty("skips").GetInt32(),
            body.GetProperty("swaps").GetInt32(), body.GetProperty("matches").GetInt32(), body.GetProperty("replays").GetInt32()));
        var league = (await ImportedLeagueAsync())!;
        Assert.Equal(league.Id, body.GetProperty("leagueId").GetInt32());
        Assert.True(league.Imported);
        Assert.Equal(DateTimeOffset.Parse(StartedAt), league.CreatedAt);
        Assert.Equal(2, league.SeasonWeeks);
        Assert.Equal(DraftState.Complete, league.Draft!.State);
        var alpha = league.Teams.Single(t => t.Name == "Team Alpha");
        Assert.Equal((AlphaCoach, "alpha", 1, 4), (alpha.CoachId, alpha.CoachName, alpha.PlayoffSeed, alpha.SkipsRemaining));

        var (slots, picks, skips, pool, rules) = await InDbAsync(async db => (
            await db.DraftSlots.Where(s => s.DraftId == league.Draft.Id).OrderBy(s => s.Position).Select(s => s.Team.Name).ToListAsync(),
            await db.Picks.Include(p => p.PokemonEntry).Where(p => p.DraftId == league.Draft.Id).OrderBy(p => p.PickNumber).ToListAsync(),
            await db.DraftSkips.Where(s => s.DraftId == league.Draft.Id).ToListAsync(),
            await db.Pokemon.Where(p => p.LeagueId == league.Id).ToListAsync(),
            await db.TierRules.Where(r => r.LeagueId == league.Id).OrderBy(r => r.Tier).ToListAsync()));
        Assert.Equal(["Team Alpha", "Team Beta", "Team Beta", "Team Alpha"], slots);
        Assert.Equal(["Snorlax", "Blissey", "Gengar", "Pikachu", "Eevee"], picks.Select(p => p.PokemonEntry.Name));
        Assert.Equal([false, false, false, true, false], picks.Select(p => p.WasAutoPick));
        Assert.Equal("Electric", picks[3].TeraType);
        Assert.Equal(DateTimeOffset.Parse("2020-01-01T12:00:00Z"), picks[0].MadeAt);
        using var passed = JsonDocument.Parse(picks[0].OtherOptions!);
        var mew = passed.RootElement.EnumerateArray().Single();
        Assert.Equal(("Mew", "mew", 151, "S"), (
            mew.GetProperty("name").GetString(), mew.GetProperty("sprite").GetString(),
            mew.GetProperty("dexNumber").GetInt32(), mew.GetProperty("tier").GetString()));
        Assert.Null(picks[1].OtherOptions);
        var skip = Assert.Single(skips);
        Assert.Equal(2, skip.AfterPickNumber);
        Assert.Contains("\"Ditto\"", skip.OtherOptions);
        Assert.Contains("\"Water\"", skip.OtherOptions);
        Assert.Equal(7, pool.Count);
        var pikachu = pool.Single(p => p.Name == "Pikachu");
        Assert.Equal((Tier.C, 25, "pikachu", 1, 6, "Normal", "Adaptability"),
            (pikachu.Tier, pikachu.DexNumber, pikachu.Sprite, pikachu.Hp, pikachu.Speed, pikachu.Type1, pikachu.HiddenAbility));
        Assert.Equal([(Tier.S, 1, 3), (Tier.C, 1, 7)], rules.Select(r => (r.Tier, r.SlotsPerTeam, r.OptionsOffered)));
    }

    [Fact]
    public async Task A_swap_retires_the_dropped_pick_and_adds_one_that_is_not_a_draft_pick()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();

        var picks = await InDbAsync(db => db.Picks.Include(p => p.PokemonEntry).Include(p => p.Team)
            .Where(p => p.Team.League.Name == Name).ToListAsync());

        var gengar = picks.Single(p => p.PokemonEntry.Name == "Gengar");
        var eevee = picks.Single(p => p.PokemonEntry.Name == "Eevee");
        Assert.Equal(DateTimeOffset.Parse(SwapAt), gengar.ReplacedAt);
        Assert.Null(gengar.PokemonEntry.DraftedByTeamId);
        Assert.True(eevee.WasReroll);
        Assert.Equal((5, "Fire", Tier.C, "Team Beta"), (eevee.PickNumber, eevee.TeraType, eevee.Tier, eevee.Team.Name));
        Assert.Equal(DateTimeOffset.Parse(SwapAt), eevee.MadeAt);
        Assert.Equal(eevee.TeamId, eevee.PokemonEntry.DraftedByTeamId);
        Assert.All(picks.Where(p => p != gengar), p => Assert.Null(p.ReplacedAt));
    }

    [Fact]
    public async Task A_mon_taken_from_another_team_leaves_that_teams_pick_retired()
    {
        var season = Season();
        season["swaps"] = new JsonArray(new JsonObject
        {
            ["team"] = Beta, ["dropped"] = "Gengar", ["added"] = "Pikachu", ["tier"] = "C", ["teraType"] = null, ["at"] = SwapAt,
        });
        season["matches"] = new JsonArray(season["matches"]![1]!.DeepClone());
        WriteSeason(season);
        (await ImportAsync()).EnsureSuccessStatusCode();

        var pikachus = await InDbAsync(db => db.Picks.Include(p => p.Team)
            .Where(p => p.Team.League.Name == Name && p.PokemonEntry.Name == "Pikachu").OrderBy(p => p.PickNumber).ToListAsync());

        Assert.Equal(["Team Alpha", "Team Beta"], pikachus.Select(p => p.Team.Name));
        Assert.Equal(DateTimeOffset.Parse(SwapAt), pikachus[0].ReplacedAt);
        Assert.Null(pikachus[1].ReplacedAt);
    }

    [Fact]
    public async Task A_game_with_a_replay_is_scored_and_recorded_like_a_live_report()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();

        var matches = await InDbAsync(db => db.Matches.Include(m => m.HomeTeam).Include(m => m.AwayTeam)
            .Where(m => m.League.Name == Name).OrderBy(m => m.Id).ToListAsync());

        var regular = matches[0];
        Assert.Equal((MatchResult.HomeWin, 2, 1, "p1"), (regular.Result, regular.HomeScore, regular.AwayScore, regular.ReplayHomeSide));
        Assert.Equal($"/api/matches/{regular.Id}/replay", regular.ReplayUrl);
        Assert.Contains("|win|Alice", regular.ReplayLog);
        Assert.Equal(DateTimeOffset.Parse(FirstGameAt), regular.ReportedAt);
        Assert.Equal((AlphaCoach, StandIn, "Alice", "Bob"),
            (regular.HomePlayerId, regular.AwayPlayerId, regular.HomePlayerName, regular.AwayPlayerName));

        var playoff = matches[2];
        Assert.Equal((1, 0, 3), (playoff.PlayoffRound, playoff.PlayoffSlot, playoff.Week));
        Assert.Equal((MatchResult.AwayWin, 1, 2, "p2"), (playoff.Result, playoff.HomeScore, playoff.AwayScore, playoff.ReplayHomeSide));
        Assert.Equal((AlphaCoach, BetaCoach, "Alice", "Bob"),
            (playoff.HomePlayerId, playoff.AwayPlayerId, playoff.HomePlayerName, playoff.AwayPlayerName));
    }

    [Fact]
    public async Task A_game_without_a_replay_keeps_its_declared_result_and_no_stats()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();

        var match = await InDbAsync(db => db.Matches.Where(m => m.League.Name == Name && m.Week == 2).SingleAsync());

        Assert.Equal((MatchResult.AwayWin, 0, 2), (match.Result, match.HomeScore, match.AwayScore));
        Assert.Null(match.ReplayLog);
        Assert.Null(match.ReplayUrl);
        Assert.Null(match.ReportedAt);
        Assert.Equal((BetaCoach, AlphaCoach), (match.HomePlayerId, match.AwayPlayerId));
        Assert.Null(match.HomePlayerName);
    }

    [Fact]
    public async Task Standings_count_regular_games_and_stats_follow_each_teams_own_pick()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();

        var league = (await ImportedLeagueAsync())!;
        var alpha = league.Teams.Single(t => t.Name == "Team Alpha");
        var beta = league.Teams.Single(t => t.Name == "Team Beta");
        Assert.Equal((2, 0), (alpha.Wins, alpha.Losses));
        Assert.Equal((0, 2), (beta.Wins, beta.Losses));

        var stats = await InDbAsync(db => db.PokemonStats.Include(s => s.Pick.PokemonEntry)
            .Where(s => s.Pick.Team.LeagueId == league.Id).ToDictionaryAsync(s => s.Pick.PokemonEntry.Name));
        var playoffStats = await InDbAsync(db => db.PlayoffStats.Include(s => s.Pick.PokemonEntry)
            .Where(s => s.Pick.Team.LeagueId == league.Id).ToDictionaryAsync(s => s.Pick.PokemonEntry.Name));
        Assert.Equal((2, 1, 1), (stats["Pikachu"].GamesPlayed, stats["Pikachu"].Kills, stats["Pikachu"].Deaths));
        Assert.Equal((1, 0, 1), (stats["Gengar"].GamesPlayed, stats["Gengar"].Kills, stats["Gengar"].Deaths));
        Assert.Equal((1, 1, 0), (stats["Eevee"].GamesPlayed, stats["Eevee"].Kills, stats["Eevee"].Deaths));
        Assert.Equal(1, playoffStats["Pikachu"].GamesPlayed);
        Assert.Equal(1, playoffStats["Eevee"].GamesPlayed);
        Assert.False(playoffStats.ContainsKey("Gengar"));
    }

    [Fact]
    public async Task Importing_again_leaves_the_same_season_not_a_second_or_a_doubled_one()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var first = (await ImportedLeagueAsync())!;
        var firstCounts = await CountsAsync(first);

        (await ImportAsync()).EnsureSuccessStatusCode();

        var second = (await ImportedLeagueAsync())!;
        Assert.Equal((first.Id, first.Draft!.Id), (second.Id, second.Draft!.Id));
        Assert.Equal(1, await InDbAsync(db => db.Leagues.CountAsync(l => l.Name == Name)));
        var alpha = second.Teams.Single(t => t.Name == "Team Alpha");
        Assert.Equal((2, 0), (alpha.Wins, alpha.Losses));
        Assert.Equal(firstCounts, await CountsAsync(second));
        Assert.Equal((2, 5, 1, 4, 3, 7, 2), (firstCounts.Teams, firstCounts.Picks, firstCounts.Skips, firstCounts.Slots,
            firstCounts.Matches, firstCounts.Pool, firstCounts.Rules));
    }

    private Task<(int Teams, int Picks, int Skips, int Slots, int Matches, int Pool, int Rules, int Games, int Kills, int PlayoffGames)>
        CountsAsync(League league) => InDbAsync(async db => (
            await db.Teams.CountAsync(t => t.LeagueId == league.Id),
            await db.Picks.CountAsync(p => p.DraftId == league.Draft!.Id),
            await db.DraftSkips.CountAsync(s => s.DraftId == league.Draft!.Id),
            await db.DraftSlots.CountAsync(s => s.DraftId == league.Draft!.Id),
            await db.Matches.CountAsync(m => m.LeagueId == league.Id),
            await db.Pokemon.CountAsync(p => p.LeagueId == league.Id),
            await db.TierRules.CountAsync(r => r.LeagueId == league.Id),
            await db.PokemonStats.Where(s => s.Pick.Team.LeagueId == league.Id).SumAsync(s => s.GamesPlayed),
            await db.PokemonStats.Where(s => s.Pick.Team.LeagueId == league.Id).SumAsync(s => s.Kills),
            await db.PlayoffStats.Where(s => s.Pick.Team.LeagueId == league.Id).SumAsync(s => s.GamesPlayed)));

    [Fact]
    public async Task An_imported_mon_takes_the_current_pokedex_sprite_over_its_old_one()
    {
        const string fixedSlug = "pikachu-fixed";
        await InDbAsync(async db =>
        {
            var currentId = (await Seasons.CurrentIdAsync(db))!.Value;
            db.Pokedex.Add(new PokedexEntry { LeagueId = currentId, Name = "Pikachu", Sprite = fixedSlug, Tier = PokedexTier.C });
            return await db.SaveChangesAsync();
        });
        WriteSeason(Season());

        (await ImportAsync()).EnsureSuccessStatusCode();

        var imported = (await ImportedLeagueAsync())!;
        var sprite = await InDbAsync(db => db.Pokemon
            .Where(p => p.LeagueId == imported.Id && p.Name == "Pikachu").Select(p => p.Sprite).SingleAsync());
        Assert.Equal(fixedSlug, sprite);
    }

    [Fact]
    public async Task The_current_season_stays_current_and_nothing_of_it_changes()
    {
        var before = await InDbAsync(async db =>
        {
            var id = (await Seasons.CurrentIdAsync(db))!.Value;
            return (Id: id, Pool: await db.Pokemon.CountAsync(p => p.LeagueId == id), Users: await db.Users.CountAsync());
        });
        WriteSeason(Season());

        (await ImportAsync()).EnsureSuccessStatusCode();

        var seasons = await _admin.GetFromJsonAsync<JsonElement>("/api/seasons");
        var listed = seasons.EnumerateArray().Select(s => (s.GetProperty("id").GetInt32(), s.GetProperty("current").GetBoolean())).ToList();
        var imported = (await ImportedLeagueAsync())!;
        Assert.Equal([(before.Id, true), (imported.Id, false)], listed);
        var after = await InDbAsync(async db => (
            Pool: await db.Pokemon.CountAsync(p => p.LeagueId == before.Id), Users: await db.Users.CountAsync()));
        Assert.Equal((before.Pool, before.Users), after);
    }

    [Fact]
    public async Task The_imported_season_has_its_own_stats_page_with_playoffs_set_apart()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var league = (await ImportedLeagueAsync())!;

        var all = await _admin.GetFromJsonAsync<JsonElement>($"/api/stats?season={league.Id}");
        var regular = await _admin.GetFromJsonAsync<JsonElement>($"/api/stats?season={league.Id}&playoffs=false");

        static Dictionary<string, int> Games(JsonElement rows) =>
            rows.EnumerateArray().ToDictionary(r => r.GetProperty("pokemon").GetString()!, r => r.GetProperty("gp").GetInt32());
        Assert.Equal(2, Games(all)["Pikachu"]);
        Assert.Equal(1, Games(all)["Eevee"]);
        Assert.Equal(1, Games(regular)["Pikachu"]);
        Assert.False(Games(regular).ContainsKey("Eevee"));
        Assert.Equal("alpha", all.EnumerateArray().First(r => r.GetProperty("pokemon").GetString() == "Pikachu").GetProperty("trainer").GetString());
    }

    [Fact]
    public async Task Nothing_generates_or_prunes_games_for_an_imported_season()
    {
        var season = Season();
        season["matches"] = new JsonArray(season["matches"]!.AsArray().Take(2).Select(m => m!.DeepClone()).ToArray());
        WriteSeason(season);
        (await ImportAsync()).EnsureSuccessStatusCode();
        var league = (await ImportedLeagueAsync())!;

        var changed = await InDbAsync(db => Playoffs.SyncAsync(db, league.Id));

        Assert.False(changed);
        Assert.Equal(2, await InDbAsync(db => db.Matches.CountAsync(m => m.LeagueId == league.Id)));
    }

    [Fact]
    public async Task A_coach_cannot_remove_or_replace_a_result_of_an_imported_season()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var matchId = await InDbAsync(db => db.Matches
            .Where(m => m.League.Name == Name && m.Week == 1).Select(m => m.Id).SingleAsync());
        var coach = await _factory.SignedInAsAsync(AlphaCoach);

        var removed = await coach.DeleteAsync($"/api/matches/{matchId}/replay");
        var replaced = await coach.PostAsJsonAsync($"/api/matches/{matchId}/replay",
            new { replayUrl = "https://replay.pokemonshowdown.com/gen9ou-1" });

        Assert.Equal(HttpStatusCode.Conflict, removed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, replaced.StatusCode);
        Assert.Equal(Seasons.ImportedError,
            (await removed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var match = await InDbAsync(db => db.Matches.SingleAsync(m => m.Id == matchId));
        Assert.Equal(MatchResult.HomeWin, match.Result);
        Assert.NotNull(match.ReplayLog);
    }

    [Fact]
    public async Task An_admin_cannot_redraft_reroll_or_restore_over_an_imported_season()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var league = (await ImportedLeagueAsync())!;
        var emptySnapshot = new { teams = Array.Empty<object>(), picks = Array.Empty<object>(), matches = Array.Empty<object>() };

        var answers = new[]
        {
            await _admin.PostAsync($"/api/admin/drafts/{league.Draft!.Id}/start", null),
            await _admin.PostAsync($"/api/admin/drafts/{league.Draft.Id}/rollback", null),
            await _admin.PostAsync($"/api/admin/drafts/{league.Draft.Id}/abort", null),
            await _admin.PostAsync($"/api/admin/leagues/{league.Id}/reroll/start", null),
            await _admin.PostAsJsonAsync($"/api/leagues/{league.Id}/snapshot", emptySnapshot),
        };

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode));
        var counts = await CountsAsync(league);
        Assert.Equal((2, 5, 3), (counts.Teams, counts.Picks, counts.Matches));
    }

    [Fact]
    public async Task The_coach_who_picked_last_cannot_roll_an_imported_draft_back()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var league = (await ImportedLeagueAsync())!;
        var lastPicker = await _factory.SignedInAsAsync(BetaCoach);

        var answer = await lastPicker.PostAsync($"/api/drafts/{league.Draft!.Id}/rollback", null);

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var counts = await CountsAsync(league);
        Assert.Equal((2, 5, 3), (counts.Teams, counts.Picks, counts.Matches));
    }

    [Fact]
    public async Task A_coach_of_a_past_season_only_is_not_handed_a_team()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var coach = await _factory.SignedInAsAsync(AlphaCoach);

        var me = await coach.GetFromJsonAsync<JsonElement>("/api/auth/me");

        Assert.Equal(0, me.GetProperty("teams").GetArrayLength());
    }

    [Fact]
    public async Task A_file_that_breaks_the_rules_is_refused_whole_with_every_problem_named()
    {
        var season = Season();
        season["matches"]![0]!["result"] = "AwayWin";
        season["draft"]!["picks"]![0]!["passed"] = new JsonArray(Passed("Missingno"));

        var problems = await ProblemsAsync(season);

        Assert.Contains("draft.picks: pick #1: passed option \"Missingno\" is not in the pool.", problems);
        Assert.Null(await ImportedLeagueAsync());

        season["draft"]!["picks"]![0]!["passed"] = new JsonArray();
        problems = await ProblemsAsync(season);

        Assert.Equal(["Match 1 (AAA vs BBB, week 1): declared result AwayWin but the replay says HomeWin."], problems);
        Assert.Null(await ImportedLeagueAsync());
    }

    [Theory]
    [InlineData("tierRules", "The season has no tier rules.")]
    [InlineData("pool", "The season has no pool.")]
    [InlineData("teams", "The season has no teams.")]
    [InlineData("draft", "The season has no draft picks.")]
    [InlineData("matches", "The season has no matches.")]
    public async Task A_file_without_a_part_of_the_season_is_refused_whether_the_part_is_null_or_absent(string part, string problem)
    {
        var nulled = Season();
        nulled[part] = null;
        var absent = Season();
        absent.Remove(part);

        Assert.Contains(problem, await ProblemsAsync(nulled));
        Assert.Contains(problem, await ProblemsAsync(absent));
        Assert.Null(await ImportedLeagueAsync());
    }

    [Fact]
    public async Task A_file_with_a_mistyped_key_does_not_wipe_the_season_it_would_replace()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var before = await CountsAsync((await ImportedLeagueAsync())!);
        var mistyped = Season();
        mistyped["team"] = mistyped["teams"]!.DeepClone();
        mistyped.Remove("teams");

        var problems = await ProblemsAsync(mistyped);

        Assert.Contains("The season has no teams.", problems);
        Assert.Equal(before, await CountsAsync((await ImportedLeagueAsync())!));
    }

    [Fact]
    public async Task A_null_entry_in_a_list_is_named_as_a_problem()
    {
        var season = Season();
        season["teams"]!.AsArray().Add(null);
        season["matches"]!.AsArray().Add(null);
        season["draft"]!["picks"]!.AsArray().Add(null);

        var problems = await ProblemsAsync(season);

        Assert.Contains(problems, p => p.StartsWith("teams:") && p.Contains("null"));
        Assert.Null(await ImportedLeagueAsync());
    }

    [Fact]
    public async Task Null_swaps_skips_and_passed_options_read_as_none()
    {
        var season = Season();
        season["swaps"] = null;
        season["draft"]!["skips"] = null;
        season["draft"]!["picks"]![0]!["passed"] = null;
        season["matches"]!.AsArray().RemoveAt(2);
        WriteSeason(season);

        var res = await ImportAsync();

        res.EnsureSuccessStatusCode();
        var counts = await CountsAsync((await ImportedLeagueAsync())!);
        Assert.Equal((4, 0), (counts.Picks, counts.Skips));
    }

    [Fact]
    public async Task A_refused_re_import_leaves_the_earlier_import_as_it_was()
    {
        WriteSeason(Season());
        (await ImportAsync()).EnsureSuccessStatusCode();
        var broken = Season();
        broken["matches"]![2]!["result"] = "HomeWin";

        var problems = await ProblemsAsync(broken);

        Assert.Single(problems);
        var league = (await ImportedLeagueAsync())!;
        Assert.Equal(2, league.Teams.Count);
        Assert.Equal(3, await InDbAsync(db => db.Matches.CountAsync(m => m.LeagueId == league.Id && m.Result != MatchResult.Pending)));
        Assert.Equal(2, league.Teams.Single(t => t.Name == "Team Alpha").Wins);
    }

    [Fact]
    public async Task A_replay_that_is_not_the_two_teams_game_is_refused()
    {
        var season = Season();
        season["draft"]!["picks"]![3]!["pokemon"] = "Ditto";
        season["draft"]!["picks"]![0]!["pokemon"] = "Mew";
        season["draft"]!["picks"]![0]!["passed"] = new JsonArray();
        season["draft"]!["skips"] = new JsonArray();

        var problems = await ProblemsAsync(season);

        Assert.Equal(2, problems.Count);
        Assert.All(problems, p => Assert.Contains("Couldn't match the replay's teams", p));
    }

    [Fact]
    public async Task It_never_overwrites_a_season_played_on_the_site()
    {
        var playedId = await InDbAsync(async db =>
        {
            var played = new League { Name = Name, OwnerId = "owner", CreatedAt = DateTimeOffset.Parse("2019-01-01T00:00:00Z") };
            played.Teams.Add(new Team { Name = "Real team", CoachId = "real", CoachName = "real" });
            db.Leagues.Add(played);
            await db.SaveChangesAsync();
            return played.Id;
        });

        var problems = await ProblemsAsync(Season());

        Assert.Equal([$"\"{Name}\" was played on the site; an import never overwrites it."], problems);
        var teams = await InDbAsync(db => db.Teams.Where(t => t.LeagueId == playedId).Select(t => t.Name).ToListAsync());
        Assert.Equal(["Real team"], teams);
    }

    [Fact]
    public async Task It_never_overwrites_the_current_season()
    {
        var current = await InDbAsync(async db => (await Seasons.NewestFirst(db).FirstAsync()).Name);
        var season = Season();
        season["name"] = current;

        var problems = await ProblemsAsync(season);

        Assert.Equal([$"\"{current}\" is the current season; an import never overwrites it."], problems);
    }

    [Fact]
    public async Task A_past_season_must_have_started_before_the_current_one()
    {
        var season = Season();
        season["startedAt"] = DateTimeOffset.UtcNow.AddDays(1).ToString("o");

        var problems = await ProblemsAsync(season);

        Assert.Contains(problems, p => p.Contains("must be earlier than the current season's start"));
        Assert.Null(await ImportedLeagueAsync());
    }

    [Fact]
    public async Task A_replay_path_cannot_leave_the_season_folder()
    {
        var season = Season();
        season["matches"]![0]!["replay"] = "../outside.json";
        Directory.CreateDirectory(_factory.HistoryDir);
        File.WriteAllText(Path.Combine(_factory.HistoryDir, "outside.json"), "{}");

        var problems = await ProblemsAsync(season);

        Assert.Equal(["Match 1 (AAA vs BBB, week 1): replay \"../outside.json\" leaves the season folder."], problems);
    }

    [Theory]
    [InlineData("no-such-season")]
    [InlineData("bad_slug")]
    [InlineData("bad.slug")]
    public async Task A_slug_that_names_no_season_folder_is_not_found(string slug)
    {
        WriteSeason(Season());

        var res = await ImportAsync(slug);

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Null(await ImportedLeagueAsync());
    }

    [Fact]
    public async Task The_importable_list_says_which_folders_are_already_in()
    {
        WriteSeason(Season());
        Directory.CreateDirectory(Path.Combine(_factory.HistoryDir, "empty-folder"));

        var before = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/seasons/importable");
        (await ImportAsync()).EnsureSuccessStatusCode();
        var after = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/seasons/importable");

        static List<(string?, string?, bool)> Listed(JsonElement list) => list.EnumerateArray()
            .Select(s => (s.GetProperty("slug").GetString(), s.GetProperty("name").GetString(), s.GetProperty("imported").GetBoolean()))
            .ToList();
        Assert.Equal([(Slug, Name, false)], Listed(before));
        Assert.Equal([(Slug, Name, true)], Listed(after));
    }

    [Fact]
    public async Task Only_an_admin_can_import_or_list()
    {
        WriteSeason(Season());
        var coach = await _factory.SignedInAsAsync("just-a-coach");

        var import = await coach.PostAsync($"/api/admin/seasons/import/{Slug}", null);
        var list = await coach.GetAsync("/api/admin/seasons/importable");

        Assert.Equal(HttpStatusCode.Forbidden, import.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Null(await ImportedLeagueAsync());
    }
}
