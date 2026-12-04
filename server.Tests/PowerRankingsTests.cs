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

    private readonly DraftLeagueFactory _factory = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private static StandingRow Row(int teamId) => new(teamId, $"coach-{teamId}", $"T{teamId}", 0, 0, 0, 0, 0, 0, 0);

    private static PowerRankings.Game Win(int winner, int loser) => new(winner, loser, MatchResult.HomeWin);

    [Fact]
    public void A_tougher_schedule_outranks_the_same_record_ahead_in_the_standings()
    {
        const int a = 1, b = 2, c = 3, d = 4, e = 5;
        var standings = new[] { b, a, c, d, e }.Select(Row).ToList();
        var games = new[] { Win(a, c), Win(b, d), Win(c, e), Win(c, d) };

        var ranked = PowerRankings.Rank(standings, games);

        Assert.Equal([a, b], ranked.Take(2).Select(r => r.Standing.TeamId));
        var top = ranked[0];
        Assert.Equal(2, top.StandingsRank);
        Assert.Equal(1.0, top.WinPct);
        Assert.Equal(1.0, top.OppWinPct);
        Assert.Equal(0.0, top.OppOppWinPct);
        Assert.Equal(0.75, top.Power);
        Assert.Equal(0.0, ranked[1].OppWinPct);
    }

    [Fact]
    public void A_draw_is_half_a_win_and_an_unknown_schedule_counts_as_neutral()
    {
        var standings = new[] { 2, 1 }.Select(Row).ToList();

        var ranked = PowerRankings.Rank(standings, [new(1, 2, MatchResult.Draw)]);

        Assert.Equal([2, 1], ranked.Select(r => r.Standing.TeamId));
        Assert.All(ranked, r =>
        {
            Assert.Equal(0.5, r.WinPct);
            Assert.Null(r.OppWinPct);
            Assert.Equal(0.5, r.Power);
        });
    }

    [Fact]
    public async Task The_endpoint_skips_playoff_and_pending_games_and_ranks_the_unplayed_last()
    {
        int t1, t2, leagueId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var league = new League { Name = "Power league", OwnerId = "owner" };
            db.Leagues.Add(league);
            await db.SaveChangesAsync();

            var teams = Enumerable.Range(1, 4)
                .Select(i => new Team { LeagueId = league.Id, Name = $"T{i}", CoachName = $"T{i}", CoachId = $"coach-{i}" })
                .ToList();
            teams[0].Wins = 1;
            teams[1].Losses = 1;
            db.Teams.AddRange(teams);
            db.Matches.AddRange(
                new Match { LeagueId = league.Id, Week = 1, HomeTeam = teams[0], AwayTeam = teams[1], Result = MatchResult.HomeWin },
                new Match { LeagueId = league.Id, Week = 1, HomeTeam = teams[2], AwayTeam = teams[3] },
                new Match
                {
                    LeagueId = league.Id, Week = 2, PlayoffRound = 1, PlayoffSlot = 0,
                    HomeTeam = teams[1], AwayTeam = teams[0], Result = MatchResult.HomeWin,
                });
            await db.SaveChangesAsync();
            (t1, t2, leagueId) = (teams[0].Id, teams[1].Id, league.Id);
        }

        var client = await _factory.SignedInAsAsync("coach-2");
        var body = await client.GetFromJsonAsync<JsonElement>($"/api/leagues/{leagueId}/power-rankings");

        Assert.Equal(t2, body.GetProperty("myTeamId").GetInt32());
        var rows = body.GetProperty("rankings").EnumerateArray().ToList();
        Assert.Equal(4, rows.Count);
        Assert.Equal(t1, rows[0].GetProperty("teamId").GetInt32());
        Assert.Equal(0.625, Math.Round(rows[0].GetProperty("power").GetDouble(), Precision));
        Assert.Equal(t2, rows[1].GetProperty("teamId").GetInt32());
        Assert.Equal(0.375, Math.Round(rows[1].GetProperty("power").GetDouble(), Precision));
        Assert.All(rows.Skip(2), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("power").ValueKind));
    }

    [Fact]
    public void Standings_places_count_only_teams_that_have_played()
    {
        const int winner = 1, idle = 2, loser = 3;
        var standings = new[] { winner, idle, loser }.Select(Row).ToList();

        var ranked = PowerRankings.Rank(standings, [Win(winner, loser)]);

        Assert.Equal([winner, loser, idle], ranked.Select(r => r.Standing.TeamId));
        Assert.Equal([1, 2, (int?)null], ranked.Select(r => r.StandingsRank));
    }
}
