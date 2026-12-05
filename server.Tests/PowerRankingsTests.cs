using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

public class PowerRankingsTests : IAsyncLifetime
{
    private const int Precision = 6;
    private const int OneSeason = 1;
    private const int AnotherSeason = 2;
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);

    private readonly DraftLeagueFactory _factory = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private static PowerRankings.Game Win(string winner, string loser, int season = OneSeason) =>
        new(winner, loser, MatchResult.HomeWin, season);

    private static Dictionary<string, string> NamedAfterThemselves(params string[] players) =>
        players.ToDictionary(p => p, p => p);

    [Fact]
    public void A_tougher_schedule_outranks_the_same_record_ahead_in_the_standings()
    {
        const string a = "a", b = "b", c = "c", d = "d", e = "e";
        var names = new Dictionary<string, string> { [a] = "Zed", [b] = "Abe", [c] = "Cy", [d] = "Di", [e] = "Ed" };
        var games = new[] { Win(a, c), Win(b, d), Win(c, e), Win(c, d) };

        var ranked = PowerRankings.Rank(games, names);

        Assert.Equal([a, b], ranked.Take(2).Select(r => r.PlayerId));
        var top = ranked[0];
        Assert.Equal(3, top.StandingsRank);
        Assert.Equal(2, ranked[1].StandingsRank);
        Assert.Equal(1.0, top.WinPct);
        Assert.Equal(1.0, top.OppWinPct);
        Assert.Equal(0.0, top.OppOppWinPct);
        Assert.Equal(0.75, top.Power);
        Assert.Equal(0.0, ranked[1].OppWinPct);
    }

    [Fact]
    public void A_draw_is_half_a_win_and_an_unknown_schedule_counts_as_neutral()
    {
        const string first = "p1", second = "p2";
        var names = new Dictionary<string, string> { [first] = "Zoe", [second] = "Amy" };

        var ranked = PowerRankings.Rank([new(first, second, MatchResult.Draw, OneSeason)], names);

        Assert.Equal([second, first], ranked.Select(r => r.PlayerId));
        Assert.All(ranked, r =>
        {
            Assert.Equal(1, r.Draws);
            Assert.Equal(0.5, r.WinPct);
            Assert.Null(r.OppWinPct);
            Assert.Equal(0.5, r.Power);
        });
    }

    [Fact]
    public void A_person_is_one_row_with_every_seasons_games_added_up()
    {
        const string a = "a", b = "b", c = "c";
        var games = new[] { Win(a, b), Win(a, c, AnotherSeason), Win(b, a, AnotherSeason) };

        var ranked = PowerRankings.Rank(games, NamedAfterThemselves(a, b, c)).ToDictionary(r => r.PlayerId);

        Assert.Equal(3, ranked.Count);
        Assert.Equal((2, 1, 2), (ranked[a].Wins, ranked[a].Losses, ranked[a].Seasons));
        Assert.Equal((1, 1, 2), (ranked[b].Wins, ranked[b].Losses, ranked[b].Seasons));
        Assert.Equal((0, 1, 1), (ranked[c].Wins, ranked[c].Losses, ranked[c].Seasons));
    }

    [Fact]
    public void The_all_time_record_ranks_by_wins_over_losses_then_wins_then_name()
    {
        const string twoUp = "two-up", late = "late", early = "early", lower = "lower", upper = "upper";
        var names = new Dictionary<string, string>
        {
            [twoUp] = "Two", [late] = "Zack", [early] = "Adam", [lower] = "dee", [upper] = "Eve",
        };
        var games = new[] { Win(twoUp, lower), Win(twoUp, upper), Win(late, lower), Win(early, upper) };

        var ranks = PowerRankings.Rank(games, names).ToDictionary(r => r.PlayerId, r => r.StandingsRank);

        Assert.Equal(1, ranks[twoUp]);
        Assert.Equal(2, ranks[early]);
        Assert.Equal(3, ranks[late]);
        Assert.Equal(4, ranks[lower]);
        Assert.Equal(5, ranks[upper]);
    }

    [Fact]
    public async Task The_endpoint_ranks_people_across_seasons_by_who_played_each_game()
    {
        const string vet = "vet", old = "old", rookie = "rookie", sub = "sub";
        const string vetAccountName = "Veteran";
        int currentId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var current = new League { Name = "Power current", OwnerId = "owner" };
            var past = new League
            {
                Name = "Power past", OwnerId = "owner", Imported = true,
                CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge,
            };
            db.Leagues.AddRange(current, past);
            await db.SaveChangesAsync();
            currentId = current.Id;

            Team Coach(League league, string id, string name) =>
                new() { LeagueId = league.Id, Name = name, CoachName = name, CoachId = id };
            var vetNow = Coach(current, vet, "vet now");
            var oldNow = Coach(current, old, "old now");
            var rookieNow = Coach(current, rookie, rookie);
            var vetThen = Coach(past, vet, "vet then");
            var oldThen = Coach(past, old, "old then");
            db.Teams.AddRange(vetNow, oldNow, rookieNow, vetThen, oldThen);
            db.Matches.AddRange(
                new Match { LeagueId = current.Id, Week = 1, HomeTeam = vetNow, AwayTeam = rookieNow, Result = MatchResult.HomeWin },
                new Match { LeagueId = current.Id, Week = 2, HomeTeam = oldNow, AwayTeam = rookieNow },
                new Match { LeagueId = past.Id, Week = 1, HomeTeam = vetThen, AwayTeam = oldThen, Result = MatchResult.HomeWin },
                new Match
                {
                    LeagueId = past.Id, Week = 2, HomeTeam = oldThen, AwayTeam = vetThen, Result = MatchResult.HomeWin,
                    AwayPlayerId = sub,
                },
                new Match
                {
                    LeagueId = past.Id, Week = 3, PlayoffRound = 1, PlayoffSlot = 0,
                    HomeTeam = oldThen, AwayTeam = vetThen, Result = MatchResult.HomeWin,
                });
            await db.SaveChangesAsync();
        }
        (await _factory.CreateClient().PostAsync($"/dev/token/{vet}?name={vetAccountName}", null)).EnsureSuccessStatusCode();

        var client = await _factory.SignedInAsAsync(vet);
        var body = await client.GetFromJsonAsync<JsonElement>("/api/power-rankings");

        var rows = body.GetProperty("rankings").EnumerateArray().ToList();
        Assert.Equal([vet, old, rookie, sub], rows.Select(r => r.GetProperty("coachId").GetString()));
        Assert.Equal([vetAccountName, "old now", rookie, sub], rows.Select(r => r.GetProperty("trainer").GetString()));
        Assert.Equal([currentId, currentId, currentId, null],
            rows.Select(r => r.GetProperty("leagueId").ValueKind == JsonValueKind.Null ? (int?)null : r.GetProperty("leagueId").GetInt32()));
        Assert.Equal([(2, 0), (1, 1), (0, 1), (0, 1)],
            rows.Select(r => (r.GetProperty("wins").GetInt32(), r.GetProperty("losses").GetInt32())));
        Assert.Equal([2, 1, 1, 1], rows.Select(r => r.GetProperty("seasons").GetInt32()));
        Assert.Equal([1, 2, 3, 4], rows.Select(r => r.GetProperty("standingsRank").GetInt32()));
        Assert.Equal([true, false, false, false], rows.Select(r => r.GetProperty("mine").GetBoolean()));
        Assert.Equal([1.0, 0.75, 0.75, 0.25], rows.Select(r => Math.Round(r.GetProperty("power").GetDouble(), Precision)));
        Assert.False(rows[0].TryGetProperty("teamId", out _));
        Assert.False(body.TryGetProperty("myTeamId", out _));
    }

    [Fact]
    public async Task A_stand_in_with_no_account_or_team_goes_by_the_Showdown_name_they_last_played_under()
    {
        const string host = "host", absent = "absent", sub = "stand-in";
        const string earlierName = "Earlier Name", laterName = "Later Name", pastSeasonName = "Past Season Name";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var current = new League { Name = "Names current", OwnerId = "owner" };
            var past = new League
            {
                Name = "Names past", OwnerId = "owner", Imported = true,
                CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge,
            };
            db.Leagues.AddRange(current, past);
            await db.SaveChangesAsync();

            Team Coach(League league, string id) =>
                new() { LeagueId = league.Id, Name = id, CoachName = id, CoachId = id };
            var hostNow = Coach(current, host);
            var absentNow = Coach(current, absent);
            var hostThen = Coach(past, host);
            var absentThen = Coach(past, absent);
            db.Teams.AddRange(hostNow, absentNow, hostThen, absentThen);
            // Saved one at a time so the ids ascend in this order: the past season's game is the newest row.
            foreach (var match in new[]
            {
                new Match
                {
                    LeagueId = current.Id, Week = 1, HomeTeam = hostNow, AwayTeam = absentNow, Result = MatchResult.HomeWin,
                    AwayPlayerId = sub, AwayPlayerName = earlierName,
                },
                new Match
                {
                    LeagueId = current.Id, Week = 2, HomeTeam = absentNow, AwayTeam = hostNow, Result = MatchResult.AwayWin,
                    HomePlayerId = sub, HomePlayerName = laterName,
                },
                new Match
                {
                    LeagueId = past.Id, Week = 1, HomeTeam = hostThen, AwayTeam = absentThen, Result = MatchResult.HomeWin,
                    AwayPlayerId = sub, AwayPlayerName = pastSeasonName,
                },
            })
            {
                db.Matches.Add(match);
                await db.SaveChangesAsync();
            }
        }

        var client = await _factory.SignedInAsAsync("anyone");
        var body = await client.GetFromJsonAsync<JsonElement>("/api/power-rankings");

        var names = body.GetProperty("rankings").EnumerateArray()
            .ToDictionary(r => r.GetProperty("coachId").GetString()!, r => r.GetProperty("trainer").GetString());
        Assert.Equal(laterName, names[sub]);
        Assert.Equal(host, names[host]);
        Assert.DoesNotContain(absent, names.Keys);
    }

    [Fact]
    public async Task One_seasons_ranking_is_no_longer_served()
    {
        int leagueId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            leagueId = await Seasons.CurrentIdAsync(db) ?? throw new InvalidOperationException("No season seeded");
        }

        var client = await _factory.SignedInAsAsync("anyone");
        var res = await client.GetAsync($"/api/leagues/{leagueId}/power-rankings");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}
