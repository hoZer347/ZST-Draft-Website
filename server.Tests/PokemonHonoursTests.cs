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
/// The playoff columns of GET /api/stats: per mon, whether it was brought into a playoff
/// game, a game of the final, and the final its team won, and its team's regular-season
/// place, null wherever the season hasn't settled it or a replay is missing.
/// </summary>
public class PokemonHonoursTests : IAsyncLifetime
{
    private const int TeamCount = 5;
    private const int Seeds = 4;
    private const string Ace = "Ace";
    private const string Bench = "Bench";
    private const string HomeSide = "p1";

    private readonly DraftLeagueFactory _factory = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private sealed record Season(int LeagueId, List<Team> Teams);

    /// <summary>A league of <see cref="TeamCount"/> teams, T1 best to T5 worst by record,
    /// each with an Ace and a Bench mon that played the regular season. With
    /// <paramref name="seeded"/> the top <see cref="Seeds"/> are seeded: semifinals T1 v T4
    /// and T2 v T3.</summary>
    private async Task<Season> SeasonAsync(
        string name,
        MatchResult regular,
        bool seeded,
        bool imported = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var league = new League { Name = name, OwnerId = "owner", Imported = imported };
        db.Leagues.Add(league);
        await db.SaveChangesAsync();

        var teams = Enumerable.Range(1, TeamCount)
            .Select(i => new Team
            {
                LeagueId = league.Id, Name = $"T{i}", CoachName = $"T{i}", CoachId = $"coach-{i}",
                Wins = TeamCount - i, Losses = i - 1, PlayoffSeed = seeded && i <= Seeds ? i : null,
            })
            .ToList();
        db.Teams.AddRange(teams);
        var draft = new Draft { LeagueId = league.Id };
        db.Drafts.Add(draft);
        await db.SaveChangesAsync();

        var pickNumber = 0;
        foreach (var team in teams)
            foreach (var role in new[] { Ace, Bench })
            {
                var mon = $"{team.Name}{role}";
                db.Picks.Add(new Pick
                {
                    DraftId = draft.Id, PickNumber = ++pickNumber, TeamId = team.Id, Tier = Tier.C,
                    PokemonEntry = new PokemonEntry { LeagueId = league.Id, Name = mon, Tier = Tier.C, Sprite = mon.ToLowerInvariant() },
                    Stat = new PokemonStat { GamesPlayed = 1 },
                });
            }
        db.Matches.Add(new Match { LeagueId = league.Id, Week = 1, HomeTeam = teams[0], AwayTeam = teams[1], Result = regular });
        await db.SaveChangesAsync();
        return new(league.Id, teams);
    }

    private enum Replay { Stored, Missing, Forfeit }

    /// <summary>Plays one playoff game, recording its replay through the stats recorder.
    /// Each side brings its Ace, and its Bench too when named in <paramref name="benchOut"/>.</summary>
    private async Task PlayAsync(
        Season season,
        int round,
        int slot,
        int home,
        int away,
        MatchResult result,
        Replay replay = Replay.Stored,
        params int[] benchOut)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var homeTeam = await db.Teams.SingleAsync(t => t.Id == season.Teams[home - 1].Id);
        var awayTeam = await db.Teams.SingleAsync(t => t.Id == season.Teams[away - 1].Id);
        var homeWon = result == MatchResult.HomeWin;
        var log = Log(homeTeam.Name, awayTeam.Name, benchOut.Contains(home), benchOut.Contains(away));
        var match = new Match
        {
            LeagueId = season.LeagueId, Week = 1 + round, PlayoffRound = round, PlayoffSlot = slot,
            HomeTeam = homeTeam, AwayTeam = awayTeam, Result = result,
            HomeScore = replay == Replay.Forfeit ? null : homeWon ? 1 : 0,
            AwayScore = replay == Replay.Forfeit ? null : homeWon ? 0 : 1,
            ReplayLog = replay == Replay.Stored ? log : null,
            ReplayHomeSide = replay == Replay.Stored ? HomeSide : null,
        };
        db.Matches.Add(match);
        await db.SaveChangesAsync();
        if (replay == Replay.Stored)
            await scope.ServiceProvider.GetRequiredService<MatchStatsRecorder>().ApplyAsync(match, HomeSide, log, result, +1);
        await db.SaveChangesAsync();
    }

    private async Task SweepAsync(
        Season season,
        int round,
        int slot,
        int home,
        int away,
        MatchResult result,
        params int[] benchOut)
    {
        await PlayAsync(season, round, slot, home, away, result, Replay.Stored, benchOut);
        await PlayAsync(season, round, slot, home, away, result, Replay.Stored, benchOut);
    }

    private static string Log(
        string home,
        string away,
        bool homeBench,
        bool awayBench)
    {
        IEnumerable<string> Preview(string side, string team, bool bench) =>
            bench ? [$"|poke|{side}|{team}{Ace}|", $"|poke|{side}|{team}{Bench}|"] : [$"|poke|{side}|{team}{Ace}|"];
        return string.Join('\n', [
            $"|player|p1|{home}|1|",
            $"|player|p2|{away}|2|",
            .. Preview("p1", home, homeBench),
            .. Preview("p2", away, awayBench),
            "|start",
            $"|switch|p1a: {home}{Ace}|{home}{Ace}|100/100",
            $"|switch|p2a: {away}{Ace}|{away}{Ace}|100/100",
            "|turn|1",
            $"|win|{home}",
        ]);
    }

    /// <summary>Each mon's (playoffs, finals, championships, place) in the season's Stats rows.</summary>
    private async Task<Dictionary<string, (int?, int?, int?, int?)>> HonoursAsync(Season season)
    {
        var client = await _factory.SignedInAsAsync("viewer");
        var res = await client.GetAsync($"/api/stats?season={season.LeagueId}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        static int? Value(JsonElement row, string key) =>
            row.GetProperty(key).ValueKind == JsonValueKind.Null ? null : row.GetProperty(key).GetInt32();
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToDictionary(
            r => r.GetProperty("pokemon").GetString()!,
            r => (Value(r, "playoffApps"), Value(r, "finalsApps"), Value(r, "championships"), Value(r, "place")));
    }

    [Fact]
    public async Task A_finished_season_credits_each_mon_with_the_stages_it_was_brought_to()
    {
        var season = await SeasonAsync("Done", MatchResult.HomeWin, seeded: true);
        await SweepAsync(season, 1, 0, 1, 4, MatchResult.AwayWin);
        await SweepAsync(season, 1, 1, 2, 3, MatchResult.HomeWin, 2);
        await SweepAsync(season, 2, 0, 2, 4, MatchResult.HomeWin, 4);

        var honours = await HonoursAsync(season);

        Assert.Equal((1, 1, 1, 2), honours["T2Ace"]);
        Assert.Equal((1, 0, 0, 2), honours["T2Bench"]);
        Assert.Equal((1, 1, 0, 4), honours["T4Ace"]);
        Assert.Equal((1, 1, 0, 4), honours["T4Bench"]);
        Assert.Equal((1, 0, 0, 1), honours["T1Ace"]);
        Assert.Equal((0, 0, 0, 1), honours["T1Bench"]);
        Assert.Equal((0, 0, 0, 3), honours["T3Bench"]);
        Assert.Equal((0, 0, 0, 5), honours["T5Ace"]);
    }

    [Fact]
    public async Task A_team_still_playing_leaves_its_unbrought_mons_unsettled()
    {
        var season = await SeasonAsync("Open", MatchResult.HomeWin, seeded: true);
        await SweepAsync(season, 1, 0, 1, 4, MatchResult.HomeWin);
        await PlayAsync(season, 1, 1, 2, 3, MatchResult.HomeWin);

        var honours = await HonoursAsync(season);

        Assert.Equal((1, null, null, 1), honours["T1Ace"]);
        Assert.Equal((null, null, null, 1), honours["T1Bench"]);
        Assert.Equal((1, null, null, 2), honours["T2Ace"]);
        Assert.Equal((null, null, null, 3), honours["T3Bench"]);
        Assert.Equal((1, 0, 0, 4), honours["T4Ace"]);
        Assert.Equal((0, 0, 0, 4), honours["T4Bench"]);
    }

    [Fact]
    public async Task A_final_game_without_its_replay_leaves_who_played_it_unknown()
    {
        var season = await SeasonAsync("Lost replay", MatchResult.HomeWin, seeded: true);
        await SweepAsync(season, 1, 0, 1, 4, MatchResult.HomeWin);
        await SweepAsync(season, 1, 1, 2, 3, MatchResult.HomeWin);
        await PlayAsync(season, 2, 0, 1, 2, MatchResult.HomeWin);
        await PlayAsync(season, 2, 0, 1, 2, MatchResult.HomeWin, Replay.Missing);

        var honours = await HonoursAsync(season);

        Assert.Equal((1, 1, 1, 1), honours["T1Ace"]);
        Assert.Equal((null, null, null, 1), honours["T1Bench"]);
        Assert.Equal((null, null, 0, 2), honours["T2Bench"]);
    }

    [Fact]
    public async Task A_playoff_game_without_its_replay_leaves_its_teams_unbrought_mons_unknown()
    {
        var season = await SeasonAsync("Lost semi", MatchResult.HomeWin, seeded: true);
        await PlayAsync(season, 1, 0, 1, 4, MatchResult.HomeWin, Replay.Missing);
        await PlayAsync(season, 1, 0, 1, 4, MatchResult.HomeWin);
        await SweepAsync(season, 1, 1, 2, 3, MatchResult.HomeWin);
        await SweepAsync(season, 2, 0, 1, 2, MatchResult.HomeWin);

        var honours = await HonoursAsync(season);

        Assert.Equal((null, 0, 0, 4), honours["T4Bench"]);
        Assert.Equal((0, 0, 0, 3), honours["T3Bench"]);
    }

    [Fact]
    public async Task An_imported_forfeit_advances_the_winner_without_bringing_anyone()
    {
        var season = await SeasonAsync("Forfeit", MatchResult.HomeWin, seeded: true, imported: true);
        await PlayAsync(season, 1, 0, 1, 4, MatchResult.AwayWin, Replay.Forfeit);
        await SweepAsync(season, 1, 1, 2, 3, MatchResult.AwayWin);
        await SweepAsync(season, 2, 0, 3, 4, MatchResult.AwayWin, 4);

        var honours = await HonoursAsync(season);

        Assert.Equal((0, 0, 0, 1), honours["T1Ace"]);
        Assert.Equal((1, 1, 1, 4), honours["T4Bench"]);
        Assert.Equal((1, 1, 0, 3), honours["T3Ace"]);
        Assert.Equal((0, 0, 0, 3), honours["T3Bench"]);
    }

    [Fact]
    public async Task An_imported_bracket_drawn_off_the_seed_order_is_read_from_its_games()
    {
        var season = await SeasonAsync("Drawn", MatchResult.HomeWin, seeded: true, imported: true);
        await SweepAsync(season, 1, 0, 1, 3, MatchResult.HomeWin);
        await SweepAsync(season, 1, 1, 2, 4, MatchResult.AwayWin);
        await SweepAsync(season, 2, 0, 1, 4, MatchResult.AwayWin);

        var honours = await HonoursAsync(season);

        Assert.Equal((1, 1, 0, 1), honours["T1Ace"]);
        Assert.Equal((1, 0, 0, 2), honours["T2Ace"]);
        Assert.Equal((1, 1, 1, 4), honours["T4Ace"]);
    }

    [Fact]
    public async Task A_season_still_in_its_regular_season_settles_nothing()
    {
        var season = await SeasonAsync("Running", MatchResult.Pending, seeded: false);

        var honours = await HonoursAsync(season);

        Assert.Equal(TeamCount * 2, honours.Count);
        Assert.All(honours.Values, h => Assert.Equal((null, null, null, null), h));
    }

    [Fact]
    public async Task An_imported_season_without_its_bracket_has_places_but_no_playoff_record()
    {
        var season = await SeasonAsync("No bracket", MatchResult.HomeWin, seeded: false, imported: true);

        var honours = await HonoursAsync(season);

        Assert.Equal((null, null, null, 1), honours["T1Ace"]);
        Assert.Equal((null, null, null, 5), honours["T5Bench"]);
    }

    [Fact]
    public async Task All_seasons_carry_each_rows_own_record()
    {
        var done = await SeasonAsync("First", MatchResult.HomeWin, seeded: true);
        await SweepAsync(done, 1, 0, 1, 4, MatchResult.HomeWin);
        await SweepAsync(done, 1, 1, 2, 3, MatchResult.HomeWin);
        await SweepAsync(done, 2, 0, 1, 2, MatchResult.HomeWin);
        await SeasonAsync("Second", MatchResult.Pending, seeded: false);

        var client = await _factory.SignedInAsAsync("viewer");
        var rows = (await client.GetFromJsonAsync<JsonElement>("/api/stats?season=all")).EnumerateArray().ToList();

        var champion = Assert.Single(rows, r => r.GetProperty("pokemon").GetString() == "T1Ace" && r.GetProperty("season").GetString() == "First");
        Assert.Equal(1, champion.GetProperty("championships").GetInt32());
        var running = Assert.Single(rows, r => r.GetProperty("pokemon").GetString() == "T1Ace" && r.GetProperty("season").GetString() == "Second");
        Assert.Equal(JsonValueKind.Null, running.GetProperty("championships").ValueKind);
    }
}
