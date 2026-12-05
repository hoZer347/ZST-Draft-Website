using DraftLeague.Web.Api;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

public record PowerRow(
    string PlayerId, string Name, string? AvatarUrl,
    int Wins, int Losses, int Draws, int Seasons, int StandingsRank,
    double? WinPct, double? OppWinPct, double? OppOppWinPct, double? Power, int? LeagueId = null);

public static class PowerRankings
{
    private const double WinWeight = 0.25;
    private const double OppWeight = 0.5;
    private const double OppOppWeight = 0.25;
    private const double Neutral = 0.5;
    private const double DrawPoints = 0.5;
    // Rounded so float noise between equal ratings can't skip the standings tiebreak.
    private const int Precision = 6;

    public record Game(string HomePlayerId, string AwayPlayerId, MatchResult Result, int LeagueId);

    /// <summary>
    /// Every played regular-season game of every season, ranked per person: each side is
    /// credited to whoever played it (the game's recorded player, else the team's coach).
    /// </summary>
    public static async Task<List<PowerRow>> RankAsync(AppDbContext db, CancellationToken ct = default)
    {
        var played = await db.Matches
            .Where(m => m.PlayoffRound == null && m.Result != MatchResult.Pending)
            .Select(m => new
            {
                m.Id,
                HomeId = m.HomePlayerId ?? m.HomeTeam.CoachId,
                AwayId = m.AwayPlayerId ?? m.AwayTeam.CoachId,
                HomeName = m.HomePlayerId == null ? null : m.HomePlayerName,
                AwayName = m.AwayPlayerId == null ? null : m.AwayPlayerName,
                m.Result,
                m.LeagueId,
            })
            .ToListAsync(ct);
        var games = played.Select(m => new Game(m.HomeId, m.AwayId, m.Result, m.LeagueId)).ToList();
        var ids = games.SelectMany(g => new[] { g.HomePlayerId, g.AwayPlayerId }).Distinct().ToList();

        var users = (await db.Users
                .Where(u => ids.Contains(u.DiscordId))
                .Select(u => new { u.DiscordId, u.Username, u.AvatarHash })
                .ToListAsync(ct))
            .ToDictionary(u => u.DiscordId);

        var seasonOrder = (await Seasons.IdsNewestFirst(db).ToListAsync(ct))
            .Select((id, i) => (id, i))
            .ToDictionary(x => x.id, x => x.i);
        var newestTeams = (await db.Teams
                .Where(t => ids.Contains(t.CoachId))
                .Select(t => new { t.CoachId, t.CoachName, t.LeagueId, t.Id })
                .ToListAsync(ct))
            .GroupBy(t => t.CoachId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(t => seasonOrder.GetValueOrDefault(t.LeagueId, int.MaxValue))
                    .ThenByDescending(t => t.Id)
                    .First());

        var showdownNames = played
            .SelectMany(m => new[]
            {
                (Id: m.HomeId, Name: m.HomeName, m.LeagueId, MatchId: m.Id),
                (Id: m.AwayId, Name: m.AwayName, m.LeagueId, MatchId: m.Id),
            })
            .Where(x => !string.IsNullOrEmpty(x.Name))
            .GroupBy(x => x.Id)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => seasonOrder.GetValueOrDefault(x.LeagueId, int.MaxValue))
                    .ThenByDescending(x => x.MatchId)
                    .First().Name!);

        var names = ids.ToDictionary(
            id => id,
            id => users.TryGetValue(id, out var u)
                ? u.Username
                : newestTeams.GetValueOrDefault(id)?.CoachName ?? showdownNames.GetValueOrDefault(id) ?? id);
        var rows = Rank(games, names);
        return rows
            .Select(r => r with
            {
                AvatarUrl = users.TryGetValue(r.PlayerId, out var u) ? AuthApi.AvatarUrl(r.PlayerId, u.AvatarHash) : r.AvatarUrl,
                LeagueId = newestTeams.GetValueOrDefault(r.PlayerId)?.LeagueId,
            })
            .ToList();
    }

    public static List<PowerRow> Rank(IReadOnlyList<Game> games, IReadOnlyDictionary<string, string> names)
    {
        var results = new Dictionary<string, List<(string Opp, double Points)>>();
        var record = new Dictionary<string, (int Wins, int Losses, int Draws)>();
        var leagues = new Dictionary<string, HashSet<int>>();
        foreach (var g in games)
        {
            var homePoints = g.Result switch { MatchResult.HomeWin => 1, MatchResult.Draw => DrawPoints, _ => 0 };
            foreach (var (player, opp, points) in new[]
            {
                (g.HomePlayerId, g.AwayPlayerId, homePoints),
                (g.AwayPlayerId, g.HomePlayerId, 1 - homePoints),
            })
            {
                if (!results.TryGetValue(player, out var list)) results[player] = list = [];
                list.Add((opp, points));
                var (w, l, d) = record.GetValueOrDefault(player);
                record[player] = points switch { 1 => (w + 1, l, d), DrawPoints => (w, l, d + 1), _ => (w, l + 1, d) };
                if (!leagues.TryGetValue(player, out var seen)) leagues[player] = seen = [];
                seen.Add(g.LeagueId);
            }
        }

        double? WinPct(string player, string? excluding = null)
        {
            var played = results[player].Where(r => r.Opp != excluding).ToList();
            return played.Count == 0 ? null : played.Average(r => r.Points);
        }
        double? Mean(IEnumerable<double?> values)
        {
            var known = values.OfType<double>().ToList();
            return known.Count == 0 ? null : known.Average();
        }

        var owp = results.Keys.ToDictionary(t => t, t => Mean(results[t].Select(r => WinPct(r.Opp, t))));
        var oowp = results.Keys.ToDictionary(t => t, t => Mean(results[t].Select(r => owp[r.Opp])));
        string NameOf(string player) => names.GetValueOrDefault(player) ?? player;
        var standingsRank = results.Keys
            .OrderByDescending(p => record[p].Wins - record[p].Losses)
            .ThenByDescending(p => record[p].Wins)
            .ThenBy(NameOf, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p, StringComparer.Ordinal)
            .Select((p, i) => (Player: p, Rank: i + 1))
            .ToDictionary(x => x.Player, x => x.Rank);

        return standingsRank
            .OrderBy(x => x.Value)
            .Select(x =>
            {
                var player = x.Key;
                var wp = WinPct(player);
                var power = wp is null ? (double?)null : Math.Round(
                    WinWeight * wp.Value + OppWeight * (owp[player] ?? Neutral) + OppOppWeight * (oowp[player] ?? Neutral),
                    Precision);
                var (wins, losses, draws) = record[player];
                return new PowerRow(
                    player, NameOf(player), null, wins, losses, draws, leagues[player].Count, x.Value,
                    wp, owp[player], oowp[player], power);
            })
            .OrderBy(r => r.Power is null)
            .ThenByDescending(r => r.Power)
            .ToList();
    }
}
