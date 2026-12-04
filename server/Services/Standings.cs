using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

public record StandingRow(
    int TeamId, string CoachId, string CoachName, int Wins, int Losses, int Draws,
    int RecordDiff, int KoDiff, int TotalKos, int TotalFaints);

/// <summary>
/// The league table the scoreboard shows and the reroll and playoffs seed from:
/// record differential (W - L, regular season only), then KO differential, then wins, then credited KOs, with
/// team id as the final stable tiebreak. KO differential is counted per game from
/// each side's faints, so an opponent's self-KO still moves it; KOs are the team's
/// credited Kills, which the scraper withholds for a self-KO. Both KO figures count
/// playoff games too unless <c>includePlayoffs</c> is false, which can't move playoff
/// seeds frozen before the playoffs began.
/// </summary>
public static class Standings
{
    public static async Task<List<StandingRow>> RankAsync(
        AppDbContext db,
        int leagueId,
        CancellationToken ct = default,
        bool includePlayoffs = true)
    {
        var teams = await db.Teams
            .Where(t => t.LeagueId == leagueId)
            .Select(t => new { t.Id, t.CoachId, t.CoachName, t.Wins, t.Losses, t.Draws })
            .ToListAsync(ct);

        var killsByTeam = await db.PokemonStats
            .Where(s => s.Pick.Team.LeagueId == leagueId && s.GamesPlayed > 0)
            .GroupBy(s => s.Pick.TeamId)
            .Select(g => new { TeamId = g.Key, Kills = g.Sum(s => s.Kills) })
            .ToDictionaryAsync(x => x.TeamId, x => x.Kills, ct);
        if (!includePlayoffs)
        {
            var playoffKills = await db.PlayoffStats
                .Where(s => s.Pick.Team.LeagueId == leagueId)
                .GroupBy(s => s.Pick.TeamId)
                .Select(g => new { TeamId = g.Key, Kills = g.Sum(s => s.Kills) })
                .ToListAsync(ct);
            foreach (var p in playoffKills)
                killsByTeam[p.TeamId] = killsByTeam.GetValueOrDefault(p.TeamId) - p.Kills;
        }

        var played = await db.Matches
            .Where(m => m.LeagueId == leagueId && m.Result != MatchResult.Pending
                        && m.ReplayLog != null && m.ReplayHomeSide != null
                        && (includePlayoffs || m.PlayoffRound == null))
            .Select(m => new { m.HomeTeamId, m.AwayTeamId, m.ReplayHomeSide, m.ReplayLog })
            .ToListAsync(ct);

        var koByTeam = new Dictionary<int, (int oppFaints, int faints)>();
        void AddGame(int teamId, int oppFaints, int faints)
        {
            var t = koByTeam.GetValueOrDefault(teamId);
            koByTeam[teamId] = (t.oppFaints + oppFaints, t.faints + faints);
        }
        foreach (var m in played)
        {
            var faints = ReplayScorer.FaintsBySide(m.ReplayLog!);
            var homeFaints = faints.GetValueOrDefault(m.ReplayHomeSide!);
            var awayFaints = faints.GetValueOrDefault(m.ReplayHomeSide == "p1" ? "p2" : "p1");
            AddGame(m.HomeTeamId, awayFaints, homeFaints);
            AddGame(m.AwayTeamId, homeFaints, awayFaints);
        }

        return teams
            .Select(t =>
            {
                var ko = koByTeam.GetValueOrDefault(t.Id);
                return new StandingRow(t.Id, t.CoachId, t.CoachName, t.Wins, t.Losses, t.Draws,
                    t.Wins - t.Losses, ko.oppFaints - ko.faints, killsByTeam.GetValueOrDefault(t.Id), ko.faints);
            })
            .OrderByDescending(s => s.RecordDiff)
            .ThenByDescending(s => s.KoDiff)
            .ThenByDescending(s => s.Wins)
            .ThenByDescending(s => s.TotalKos)
            .ThenBy(s => s.TeamId)
            .ToList();
    }
}
