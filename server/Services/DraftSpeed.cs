using DraftLeague.Web.Api;
using DraftLeague.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// How long each coach takes on the clock: the median time from going on the clock to
/// picking or skipping, over every turn they took, timed-out ones included. A turn began at
/// its recorded TurnStartedAt, or for turns from before that was recorded, at the draft's
/// previous pick or skip; a draft's first such turn has no start and is left out.
/// </summary>
public static class DraftSpeed
{
    public sealed record Drafter(string CoachId, int LeagueId, string Name, string? AvatarUrl, bool Mine, int Turns, double MedianSeconds);

    private sealed record Turn(int DraftId, int PicksBefore, bool IsPick, DateTimeOffset MadeAt, int Id, DateTimeOffset? StartedAt, string CoachId);

    private const int OwnPick = 1;

    public static async Task<List<Drafter>> ComputeAsync(
        AppDbContext db,
        IReadOnlyCollection<int> leagueIds,
        string? myId,
        CancellationToken ct = default)
    {
        var picks = await db.Picks
            .Where(p => leagueIds.Contains(p.Draft.LeagueId) && !p.WasReroll)
            .Select(p => new Turn(p.DraftId, p.PickNumber - OwnPick, true, p.MadeAt, p.Id, p.TurnStartedAt, p.Team.CoachId))
            .ToListAsync(ct);
        var skips = await db.DraftSkips
            .Where(s => leagueIds.Contains(s.Draft.LeagueId))
            .Select(s => new Turn(s.DraftId, s.AfterPickNumber, false, s.MadeAt, s.Id, s.TurnStartedAt, s.Team.CoachId))
            .ToListAsync(ct);

        var seconds = new Dictionary<string, List<double>>();
        foreach (var draft in picks.Concat(skips).GroupBy(t => t.DraftId))
        {
            DateTimeOffset? previous = null;
            foreach (var turn in draft
                .OrderBy(t => t.PicksBefore)
                .ThenBy(t => t.IsPick)
                .ThenBy(t => t.MadeAt)
                .ThenBy(t => t.Id))
            {
                var start = turn.StartedAt ?? previous;
                previous = turn.MadeAt;
                if (start is null || start > turn.MadeAt) continue;
                if (!seconds.TryGetValue(turn.CoachId, out var list))
                    seconds[turn.CoachId] = list = [];
                list.Add((turn.MadeAt - start.Value).TotalSeconds);
            }
        }

        var names = (await db.Teams
                .Where(t => leagueIds.Contains(t.LeagueId))
                .Select(t => new { t.CoachId, t.CoachName, t.League.CreatedAt, t.LeagueId })
                .ToListAsync(ct))
            .GroupBy(t => t.CoachId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.LeagueId).First());

        var avatars = await ScheduleApi.CoachAvatarsAsync(db, seconds.Keys, ct);
        return seconds
            .Select(s => new Drafter(s.Key, names[s.Key].LeagueId, names[s.Key].CoachName, avatars[s.Key], myId is not null && s.Key == myId, s.Value.Count, Median(s.Value)))
            .OrderBy(d => d.MedianSeconds)
            .ThenByDescending(d => d.Turns)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }
}
