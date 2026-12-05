using DraftLeague.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// The stored team pastes Random ZST deals sets from, each once, newest season first, with
/// every game it was brought to: who brought it (their current name), the season's number
/// and the week. A paste tied to no game has no origins.
/// </summary>
public static class RandomPoolPastes
{
    public sealed record Origin(string Trainer, int Season, int Week);

    public sealed record Paste(string Export, IReadOnlyList<Origin> Origins);

    public static async Task<List<Paste>> ListAsync(AppDbContext db, CancellationToken ct = default)
    {
        var rows = await db.TeamPastes
            .OrderByDescending(p => p.League.CreatedAt)
            .ThenByDescending(p => p.LeagueId)
            .ThenByDescending(p => p.Id)
            .Select(p => new
            {
                p.Export,
                p.LeagueId,
                p.CoachId,
                p.CoachName,
                Weeks = p.Games.Select(g => g.Match.Week).ToList(),
            })
            .ToListAsync(ct);
        var seasons = await Seasons.NumbersAsync(db, ct);
        var trainers = await CurrentCoachNamesAsync(db, ct);

        var pastes = new List<Paste>();
        var byExport = new Dictionary<string, List<Origin>>();
        foreach (var row in rows)
        {
            if (!byExport.TryGetValue(row.Export, out var origins))
            {
                origins = [];
                byExport.Add(row.Export, origins);
                pastes.Add(new Paste(row.Export, origins));
            }
            var trainer = trainers.GetValueOrDefault(row.CoachId, row.CoachName);
            foreach (var week in row.Weeks)
            {
                var origin = new Origin(trainer, seasons[row.LeagueId], week);
                if (!origins.Contains(origin))
                    origins.Add(origin);
            }
        }
        foreach (var origins in byExport.Values)
            origins.Sort((a, b) => a.Season != b.Season ? a.Season.CompareTo(b.Season) : a.Week.CompareTo(b.Week));
        return pastes;
    }

    private static async Task<Dictionary<string, string>> CurrentCoachNamesAsync(AppDbContext db, CancellationToken ct)
    {
        var teams = await db.Teams
            .OrderByDescending(t => t.League.CreatedAt)
            .ThenByDescending(t => t.LeagueId)
            .Select(t => new { t.CoachId, t.CoachName })
            .ToListAsync(ct);
        var names = new Dictionary<string, string>();
        foreach (var team in teams)
            names.TryAdd(team.CoachId, team.CoachName);
        return names;
    }
}
