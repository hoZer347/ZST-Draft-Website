using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Web;

namespace DraftLeague.Web.Services;

/// <summary>Works out which reminders are due right now. Pure of side effects: the keys it
/// returns are what <see cref="DiscordReminders"/> queues, sends and expires.</summary>
public static class DiscordReminderPlanner
{
    public sealed record Planned(string Key, int LeagueId, string UserId, DiscordReminderKind Kind, string Content);

    private const int DaysInWeek = 7;
    private const string PickUpContent = "Your pick is up!";
    private const int OneHour = 1;
    private const string MarkdownSpecials = "\\*_~`|>";
    private const string TabParameter = "tab";
    private const string DraftTab = "draft";
    private const string ScheduleTab = "schedule";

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
        {
            await PlanMatchesAsync(db, options, league, teams, now, planned, ct);
            if (!string.IsNullOrWhiteSpace(options.ReplaysChannelId))
                await PlanStartsAsync(db, options, league, teams, now, planned, ct);
        }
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

    /// <summary>A masked link showing the site's host, opening <paramref name="tab"/>; the
    /// angle brackets stop Discord adding a preview card under every reminder. Any query
    /// and fragment already in <paramref name="url"/> are kept.</summary>
    public static string SiteLink(string url, string tab)
    {
        var target = new UriBuilder(url);
        var query = HttpUtility.ParseQueryString(target.Query);
        query[TabParameter] = tab;
        target.Query = query.ToString();
        return $"[{target.Host}](<{target.Uri.AbsoluteUri}>)";
    }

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
                $"{PickUpContent}\n{SiteLink(options.SiteUrl, DraftTab)}"));
        }
    }

    private static string Label(Match match, int? rounds)
        => match.PlayoffRound is int round ? Playoffs.RoundName(round, rounds!.Value) : $"Week {match.Week}";

    private static string EscapeMarkdown(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (MarkdownSpecials.Contains(c)) escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    private static async Task PlanStartsAsync(
        AppDbContext db,
        DiscordNotifyOptions options,
        League league,
        Dictionary<int, Team> teams,
        DateTimeOffset now,
        List<Planned> planned,
        CancellationToken ct)
    {
        var started = await db.Matches
            .AsNoTracking()
            .Where(m => m.LeagueId == league.Id && m.Result == MatchResult.Pending && m.LiveBattleRoom != null)
            .ToListAsync(ct);
        int? rounds = null;

        foreach (var match in started)
        {
            if (match.LiveBattleStartedAt is not DateTimeOffset startedAt || now - startedAt >= options.StartWindow) continue;
            if (!teams.TryGetValue(match.HomeTeamId, out var home) || !teams.TryGetValue(match.AwayTeamId, out var away)) continue;

            string label;
            if (match.PlayoffRound is int round)
            {
                rounds ??= await Playoffs.RoundCountAsync(db, league.Id, ct);
                var game = await db.Matches.CountAsync(
                    m => m.LeagueId == league.Id
                        && m.PlayoffRound == round
                        && m.PlayoffSlot == match.PlayoffSlot
                        && m.Id <= match.Id,
                    ct);
                label = $"{Label(match, rounds)}, game {game}";
            }
            else
                label = Label(match, rounds);

            var userId = new[] { home.CoachId, away.CoachId }.FirstOrDefault(DiscordApi.IsSnowflake) ?? "";
            planned.Add(new Planned(
                $"start:{match.Id}",
                league.Id,
                userId,
                DiscordReminderKind.MatchStart,
                $"{label} of {league.Name}: **{EscapeMarkdown(home.CoachName)}** vs **{EscapeMarkdown(away.CoachName)}** has started. Watch live: {options.WatchUrl}{match.LiveBattleRoom}"));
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

            if (match.PlayoffRound is not null)
                rounds ??= await Playoffs.RoundCountAsync(db, league.Id, ct);
            var label = Label(match, rounds);

            var unix = due.ToUnixTimeSeconds();
            var link = SiteLink(options.SiteUrl, ScheduleTab);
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
