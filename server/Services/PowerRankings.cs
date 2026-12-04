using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

public record PowerRow(
    StandingRow Standing, int? StandingsRank,
    double? WinPct, double? OppWinPct, double? OppOppWinPct, double? Power);

public static class PowerRankings
{
    private const double WinWeight = 0.25;
    private const double OppWeight = 0.5;
    private const double OppOppWeight = 0.25;
    private const double Neutral = 0.5;
    private const double DrawPoints = 0.5;
    // Rounded so float noise between equal ratings can't skip the standings tiebreak.
    private const int Precision = 6;

    public record Game(int HomeTeamId, int AwayTeamId, MatchResult Result);

    public static async Task<List<PowerRow>> RankAsync(AppDbContext db, int leagueId, CancellationToken ct = default)
    {
        var standings = await Standings.RankAsync(db, leagueId, ct);
        var games = await db.Matches
            .Where(m => m.LeagueId == leagueId && m.PlayoffRound == null && m.Result != MatchResult.Pending)
            .Select(m => new Game(m.HomeTeamId, m.AwayTeamId, m.Result))
            .ToListAsync(ct);
        return Rank(standings, games);
    }

    public static List<PowerRow> Rank(IReadOnlyList<StandingRow> standings, IReadOnlyList<Game> games)
    {
        var results = standings.ToDictionary(s => s.TeamId, _ => new List<(int Opp, double Points)>());
        foreach (var g in games)
        {
            if (!results.ContainsKey(g.HomeTeamId) || !results.ContainsKey(g.AwayTeamId)) continue;
            var homePoints = g.Result switch { MatchResult.HomeWin => 1, MatchResult.Draw => DrawPoints, _ => 0 };
            results[g.HomeTeamId].Add((g.AwayTeamId, homePoints));
            results[g.AwayTeamId].Add((g.HomeTeamId, 1 - homePoints));
        }

        double? WinPct(int team, int? excluding = null)
        {
            var played = results[team].Where(r => r.Opp != excluding).ToList();
            return played.Count == 0 ? null : played.Average(r => r.Points);
        }
        double? Mean(IEnumerable<double?> values)
        {
            var known = values.OfType<double>().ToList();
            return known.Count == 0 ? null : known.Average();
        }

        var owp = results.Keys.ToDictionary(t => t, t => Mean(results[t].Select(r => WinPct(r.Opp, t))));
        var oowp = results.Keys.ToDictionary(t => t, t => Mean(results[t].Select(r => owp[r.Opp])));
        var standingsRank = standings
            .Where(s => results[s.TeamId].Count > 0)
            .Select((s, i) => (s.TeamId, Rank: i + 1))
            .ToDictionary(x => x.TeamId, x => x.Rank);

        return standings
            .Select(s =>
            {
                var wp = WinPct(s.TeamId);
                var power = wp is null ? (double?)null : Math.Round(
                    WinWeight * wp.Value + OppWeight * (owp[s.TeamId] ?? Neutral) + OppOppWeight * (oowp[s.TeamId] ?? Neutral),
                    Precision);
                return new PowerRow(s, standingsRank.TryGetValue(s.TeamId, out var rank) ? rank : (int?)null, wp, owp[s.TeamId], oowp[s.TeamId], power);
            })
            .OrderBy(r => r.Power is null)
            .ThenByDescending(r => r.Power)
            .ToList();
    }
}
