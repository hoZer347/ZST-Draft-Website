using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>Works out which reminders are due right now. Pure of side effects: the keys it
/// returns are what <see cref="DiscordReminders"/> queues, sends and expires.</summary>
public static class DiscordReminderPlanner
{
    public sealed record Planned(string Key, int LeagueId, string UserId, DiscordReminderKind Kind, string Content);

    private const int DaysInWeek = 7;
    private const string PickUpContent = "Your pick is up!";
    private const int OneHour = 1;

    public static async Task<List<Planned>> PlanAsync(
        AppDbContext db,
        DiscordNotifyOptions options,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        var planned = new List<Planned>();
        var leagueId = await Seasons.CurrentIdAsync(db, ct);
        if (leagueId is not { } id) return planned;

        var league = await db.Leagues.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (league is null || league.Imported || league.Simulated) return planned;

        var teams = await db.Teams.AsNoTracking().Where(t => t.LeagueId == id).ToDictionaryAsync(t => t.Id, ct);
        var draft = await db.Drafts
            .AsNoTracking()
            .Include(d => d.Order)
            .FirstOrDefaultAsync(d => d.LeagueId == league.Id, ct);
        if (draft?.State == DraftState.Running)
            PlanDraft(options, league, draft, teams, planned);
        if (draft is null || draft.State == DraftState.Complete)
            await PlanMatchesAsync(db, options, league, teams, now, planned, ct);
        return planned;
    }

    public static DateTimeOffset ReminderAt(DateTimeOffset due, DiscordNotifyOptions options)
        => LocalBefore(due, options.ReminderDay, options.ReminderTime, options.TimeZone);

    public static DateTimeOffset NoticeAt(DateTimeOffset due, DiscordNotifyOptions options)
        => LocalBefore(due, options.NoticeDay, options.NoticeTime, options.TimeZone);

    /// <summary>The most recent <paramref name="day"/> on or before the local date of
    /// <paramref name="due"/>, at <paramref name="time"/> local, as UTC.</summary>
    public static DateTimeOffset LocalBefore(DateTimeOffset due, DayOfWeek day, TimeSpan time, string timeZone)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        var local = TimeZoneInfo.ConvertTime(due, zone).Date;
        var back = ((int)local.DayOfWeek - (int)day + DaysInWeek) % DaysInWeek;
        var at = DateTime.SpecifyKind(local.AddDays(-back) + time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(at)) at = at.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(at, zone), TimeSpan.Zero);
    }

    /// <summary>Whole hours until <paramref name="due"/>, rounded up so a reminder never
    /// promises more time than is left.</summary>
    public static string HoursLeft(DateTimeOffset due, DateTimeOffset now)
    {
        var hours = (int)Math.Ceiling((due - now).TotalHours);
        return hours == OneHour ? $"{hours} hour" : $"{hours} hours";
    }

    /// <summary>A masked link showing the site's host; the angle brackets stop Discord
    /// adding a preview card under every reminder.</summary>
    public static string SiteLink(string url) => $"[{new Uri(url).Host}](<{url}>)";

    private static void PlanDraft(
        DiscordNotifyOptions options,
        League league,
        Draft draft,
        Dictionary<int, Team> teams,
        List<Planned> planned)
    {
        var active = DraftEngine.ActiveSlots(draft);
        foreach (var slot in active)
        {
            var justPicked = draft.Order.Any(o => o.Position == slot.Position - 1 && o.TeamId == slot.TeamId && o.Done);
            if (justPicked || !teams.TryGetValue(slot.TeamId, out var team) || !DiscordApi.IsSnowflake(team.CoachId)) continue;

            planned.Add(new Planned(
                $"pick:{draft.Id}:{slot.Position}:{slot.TurnStartedAt!.Value.ToUnixTimeSeconds()}",
                league.Id,
                team.CoachId,
                DiscordReminderKind.PickUp,
                $"{PickUpContent}\n{SiteLink(options.SiteUrl)}"));
        }
    }

    private static async Task PlanMatchesAsync(
        AppDbContext db,
        DiscordNotifyOptions options,
        League league,
        Dictionary<int, Team> teams,
        DateTimeOffset now,
        List<Planned> planned,
        CancellationToken ct)
    {
        var matches = await db.Matches
            .AsNoTracking()
            .Where(m => m.LeagueId == league.Id && m.Result == MatchResult.Pending && m.ScheduledFor != null)
            .ToListAsync(ct);
        int? rounds = null;

        foreach (var match in matches)
        {
            var due = match.ScheduledFor!.Value;
            if (now >= due || now < NoticeAt(due, options)) continue;
            if (!teams.TryGetValue(match.HomeTeamId, out var home) || !teams.TryGetValue(match.AwayTeamId, out var away)) continue;

            string label;
            if (match.PlayoffRound is int round)
            {
                rounds ??= await Playoffs.RoundCountAsync(db, league.Id, ct);
                label = Playoffs.RoundName(round, rounds.Value);
            }
            else
                label = $"Week {match.Week}";

            var unix = due.ToUnixTimeSeconds();
            var link = SiteLink(options.SiteUrl);
            var saturday = now >= ReminderAt(due, options);
            foreach (var (team, opponent) in new[] { (home, away), (away, home) })
            {
                if (!DiscordApi.IsSnowflake(team.CoachId)) continue;

                planned.Add(new Planned(
                    $"match:{match.Id}:{team.Id}",
                    league.Id,
                    team.CoachId,
                    DiscordReminderKind.MatchUpcoming,
                    $"{label} of {league.Name}: your match against {opponent.CoachName} is due <t:{unix}:F> (<t:{unix}:R>).\n{link}"));
                if (saturday)
                    planned.Add(new Planned(
                        $"saturday:{match.Id}:{team.Id}",
                        league.Id,
                        team.CoachId,
                        DiscordReminderKind.MatchSaturday,
                        $"Reminder: your {label} match against {opponent.CoachName} in {league.Name} hasn't been played yet. Due in {HoursLeft(due, now)}.\n{link}"));
            }
        }
    }
}
