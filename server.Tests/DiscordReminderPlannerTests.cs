using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// What the Discord bot would announce at a moment: whose pick is up, which matches' weeks
/// have started and which are still unplayed on reminder day, for the current season only.
/// </summary>
public sealed class DiscordReminderPlannerTests : IAsyncLifetime
{
    private const string LeagueName = "ZST Test";
    private const string SiteUrl = "https://zst.loomhozer.ca/";
    private const string DraftLink = "[zst.loomhozer.ca](<https://zst.loomhozer.ca/?tab=draft>)";
    private const string ScheduleLink = "[zst.loomhozer.ca](<https://zst.loomhozer.ca/?tab=schedule>)";
    private const string DemoSiteUrl = "http://localhost:5230/?as=" + CoachA;
    private const string SeasonFragment = "#ZST%205";
    private const string CoachA = "100000000000000001";
    private const string CoachB = "100000000000000002";
    private const string CoachC = "100000000000000003";
    private const int PickSeconds = 600;
    private const int SlotsPerTeam = 2;
    private const int DaysPerWeek = 7;
    private const int Week = 3;
    private const string ReplaysChannel = "300000000000000003";
    private const string WatchUrl = "https://play.loomhozer.ca/";
    private const string Room = "battle-gen9championszstseason4-7";
    private const string OtherRoom = "battle-gen9championszstseason4-8";

    private static readonly DateTimeOffset Now = new(2026, 12, 8, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SundayDue = new(2026, 12, 13, 23, 59, 0, TimeSpan.Zero);

    private readonly DraftLeagueFactory m_factory = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await ((IAsyncLifetime)m_factory).DisposeAsync();

    #region Draft

    [Fact]
    public async Task EachTurnOnTheClockGetsAPickNotice()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var draftId = await SeedDraftAsync(leagueId, teams, done: 0, active: [0, 1], Now.AddSeconds(PickSeconds));

        var planned = await PlanAsync(new DiscordNotifyOptions());

        var picks = planned.Where(p => p.Kind == DiscordReminderKind.PickUp).OrderBy(p => p.Key).ToList();
        Assert.Equal([CoachA, CoachB], picks.Select(p => p.UserId));
        Assert.Equal($"pick:{draftId}:0:{Now.ToUnixTimeSeconds()}", picks[0].Key);
        Assert.All(picks, p => Assert.Equal($"Your pick is up!\n{DraftLink}", p.Content));
        Assert.All(picks, p => Assert.Equal(leagueId, p.LeagueId));
        Assert.Equal(2, planned.Count);
    }

    [Fact]
    public async Task ASnakeTurnAroundSkipsThePickNoticeForTheTeamThatJustPicked()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        await SeedDraftAsync(leagueId, teams, done: 3, active: [3, 4], Now.AddSeconds(PickSeconds));

        var planned = await PlanAsync(new DiscordNotifyOptions());

        Assert.Equal(CoachB, Assert.Single(planned).UserId);
    }

    [Fact]
    public async Task ADraftThatIsNotRunningAnnouncesNothing()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var draftId = await SeedDraftAsync(leagueId, teams, done: 0, active: [0, 1], Now.AddSeconds(PickSeconds));
        await WithDbAsync(async db =>
        {
            (await db.Drafts.FindAsync(draftId))!.State = DraftState.Complete;
            await db.SaveChangesAsync();
        });

        Assert.Empty(await PlanAsync(new DiscordNotifyOptions()));
    }

    [Fact]
    public async Task MatchesWaitForTheDraftToFinishSinceItsEndSetsTheirDates()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var draftId = await SeedDraftAsync(leagueId, teams, done: 0, active: [0, 1], Now.AddSeconds(PickSeconds));
        await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue);

        Assert.All(await PlanAsync(new DiscordNotifyOptions()), p => Assert.Equal(DiscordReminderKind.PickUp, p.Kind));

        await WithDbAsync(async db =>
        {
            (await db.Drafts.FindAsync(draftId))!.State = DraftState.Complete;
            await db.SaveChangesAsync();
        });

        Assert.Contains(await PlanAsync(new DiscordNotifyOptions()), p => p.Kind == DiscordReminderKind.MatchUpcoming);
    }

    #endregion

    #region Matches

    [Fact]
    public async Task AMatchWhoseWeekHasStartedNoticesBothCoaches()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var matchId = await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue);

        var planned = await PlanAsync(new DiscordNotifyOptions());

        var notices = planned.Where(p => p.Kind == DiscordReminderKind.MatchUpcoming).OrderBy(p => p.UserId).ToList();
        Assert.Equal([CoachA, CoachB], notices.Select(p => p.UserId));
        Assert.Equal($"match:{matchId}:{teams[0]}", notices[0].Key);
        var due = SundayDue.ToUnixTimeSeconds();
        Assert.Equal(
            $"Week {Week} of {LeagueName}: your match against Coach B is due <t:{due}:F> (<t:{due}:R>).\n{ScheduleLink}",
            notices[0].Content);
        Assert.Contains("against Coach A", notices[1].Content);
        Assert.DoesNotContain(planned, p => p.Kind == DiscordReminderKind.MatchSaturday);
    }

    [Fact]
    public async Task ANextWeekMatchIsNoticedFromMidnightMondayEastern()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue.AddDays(DaysPerWeek));
        var options = new DiscordNotifyOptions();
        var mondayMidnightEastern = new DateTimeOffset(2026, 12, 14, 5, 0, 0, TimeSpan.Zero);

        Assert.Empty(await PlanAsync(options));
        Assert.Empty(await PlanAsync(options, mondayMidnightEastern.AddMinutes(-1)));
        Assert.Equal(
            2,
            (await PlanAsync(options, mondayMidnightEastern)).Count(p => p.Kind == DiscordReminderKind.MatchUpcoming));
    }

    [Fact]
    public async Task PlayedUndatedAndOverdueMatchesAnnounceNothing()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var played = await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue);
        await SeedMatchAsync(leagueId, teams[0], teams[2], due: null);
        await SeedMatchAsync(leagueId, teams[1], teams[2], Now.AddMinutes(-1));
        await WithDbAsync(async db =>
        {
            (await db.Matches.FindAsync(played))!.Result = MatchResult.HomeWin;
            await db.SaveChangesAsync();
        });

        Assert.Empty(await PlanAsync(new DiscordNotifyOptions()));
    }

    [Fact]
    public async Task AnUnplayedMatchGetsTheSaturdayReminderFromNineEastern()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var matchId = await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue);
        var options = new DiscordNotifyOptions();
        var nineEastern = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);

        Assert.DoesNotContain(
            await PlanAsync(options, nineEastern.AddMinutes(-1)),
            p => p.Kind == DiscordReminderKind.MatchSaturday);

        var reminders = (await PlanAsync(options, nineEastern))
            .Where(p => p.Kind == DiscordReminderKind.MatchSaturday)
            .OrderBy(p => p.UserId)
            .ToList();
        Assert.Equal([CoachA, CoachB], reminders.Select(p => p.UserId));
        Assert.Equal($"saturday:{matchId}:{teams[0]}", reminders[0].Key);
        Assert.Equal(
            $"Reminder: your Week {Week} match against Coach B in {LeagueName} hasn't been played yet. Due in 34 hours.\n{ScheduleLink}",
            reminders[0].Content);
    }

    [Theory]
    [InlineData(34 * 60 - 1, "34 hours")]
    [InlineData(60, "1 hour")]
    [InlineData(1, "1 hour")]
    [InlineData(61, "2 hours")]
    public void TheReminderCountsWholeHoursLeftRoundedUp(int minutesLeft, string expected)
    {
        Assert.Equal(expected, DiscordReminderPlanner.HoursLeft(SundayDue, SundayDue.AddMinutes(-minutesLeft)));
    }

    [Fact]
    public void TheSiteIsAMaskedLinkWithoutAPreviewToTheTabItNames()
    {
        Assert.Equal(DraftLink, DiscordReminderPlanner.SiteLink(SiteUrl, "draft"));
    }

    [Fact]
    public async Task APickNoticeOnTheDemoSiteOpensTheDraftTabAsTheCoach()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        await SeedDraftAsync(leagueId, teams, done: 0, active: [0], Now.AddSeconds(PickSeconds));

        var pick = Assert.Single(await PlanAsync(new DiscordNotifyOptions { SiteUrl = DemoSiteUrl }));

        Assert.Equal($"Your pick is up!\n[localhost](<{DemoSiteUrl}&tab=draft>)", pick.Content);
    }

    [Fact]
    public void ASiteLinkKeepsTheSeasonItNames()
    {
        Assert.Equal(
            $"[zst.loomhozer.ca](<{SiteUrl}?tab=draft{SeasonFragment}>)",
            DiscordReminderPlanner.SiteLink(SiteUrl + SeasonFragment, "draft"));
    }

    [Fact]
    public async Task APlayoffMatchIsLabelledByItsRound()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var matchId = await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue);
        await WithDbAsync(async db =>
        {
            var seed = 1;
            foreach (var team in db.Teams.Where(t => t.LeagueId == leagueId))
                team.PlayoffSeed = seed++;
            (await db.Matches.FindAsync(matchId))!.PlayoffRound = Playoffs.RoundCount(seed - 1);
            await db.SaveChangesAsync();
        });

        var notice = (await PlanAsync(new DiscordNotifyOptions()))
            .First(p => p.Kind == DiscordReminderKind.MatchUpcoming);

        Assert.StartsWith($"Final of {LeagueName}: ", notice.Content);
    }

    #endregion

    #region Match starts

    private static DiscordNotifyOptions Replays() => new() { ReplaysChannelId = ReplaysChannel };

    private Task MarkLiveAsync(int matchId, string room = Room) =>
        WithDbAsync(async db =>
        {
            var match = (await db.Matches.FindAsync(matchId))!;
            match.LiveBattleRoom = room;
            match.LiveBattleStartedAt = Now;
            await db.SaveChangesAsync();
        });

    [Fact]
    public async Task ALiveOfficialMatchIsAnnouncedWithItsWatchLink()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var matchId = await SeedMatchAsync(leagueId, teams[0], teams[1], due: null);
        await MarkLiveAsync(matchId);

        var start = Assert.Single(await PlanAsync(Replays()));

        Assert.Equal(DiscordReminderKind.MatchStart, start.Kind);
        Assert.Equal($"start:{matchId}", start.Key);
        Assert.Equal(leagueId, start.LeagueId);
        Assert.Equal(CoachA, start.UserId);
        Assert.Equal($"Week {Week} of {LeagueName}: **Coach A** vs **Coach B** has started. Watch live: {WatchUrl}{Room}", start.Content);
    }

    [Fact]
    public async Task NothingIsAnnouncedWithoutAReplaysChannel()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var matchId = await SeedMatchAsync(leagueId, teams[0], teams[1], due: null);
        await MarkLiveAsync(matchId);

        Assert.Empty(await PlanAsync(new DiscordNotifyOptions()));
    }

    [Fact]
    public async Task AMatchThatIsNotLiveOrAlreadyRecordedIsNotAnnounced()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        await SeedMatchAsync(leagueId, teams[0], teams[1], due: null);
        var recorded = await SeedMatchAsync(leagueId, teams[1], teams[2], due: null);
        await MarkLiveAsync(recorded);
        await WithDbAsync(async db =>
        {
            var match = (await db.Matches.FindAsync(recorded))!;
            match.Result = MatchResult.HomeWin;
            match.HomeScore = 2;
            await db.SaveChangesAsync();
        });

        Assert.Empty(await PlanAsync(Replays()));
    }

    [Fact]
    public async Task EachGameOfAPlayoffSeriesIsAnnouncedWithItsNumberAndNoScore()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var game1 = await SeedMatchAsync(leagueId, teams[0], teams[1], due: null);
        var game2 = await SeedMatchAsync(leagueId, teams[0], teams[1], due: null);
        await WithDbAsync(async db =>
        {
            var seed = 1;
            foreach (var team in db.Teams.Where(t => t.LeagueId == leagueId))
                team.PlayoffSeed = seed++;
            var final = Playoffs.RoundCount(seed - 1);
            foreach (var match in db.Matches.Where(m => m.Id == game1 || m.Id == game2))
            {
                match.PlayoffRound = final;
                match.PlayoffSlot = 0;
            }
            var first = (await db.Matches.FindAsync(game1))!;
            first.Result = MatchResult.HomeWin;
            first.HomeScore = 3;
            await db.SaveChangesAsync();
        });
        await MarkLiveAsync(game2, OtherRoom);

        var start = Assert.Single(await PlanAsync(Replays()));

        Assert.Equal($"start:{game2}", start.Key);
        Assert.Equal($"Final, game 2 of {LeagueName}: **Coach A** vs **Coach B** has started. Watch live: {WatchUrl}{OtherRoom}", start.Content);
    }

    [Fact]
    public async Task CoachNamesAreEscapedAndNeverPinged()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var matchId = await SeedMatchAsync(leagueId, teams[0], teams[1], due: null);
        await MarkLiveAsync(matchId);
        await WithDbAsync(async db =>
        {
            (await db.Teams.FindAsync(teams[0]))!.CoachName = "a_b*c";
            await db.SaveChangesAsync();
        });

        var start = Assert.Single(await PlanAsync(Replays()));

        Assert.Contains(@"**a\_b\*c** vs **Coach B**", start.Content);
        Assert.DoesNotContain("<@", start.Content);
    }

    [Fact]
    public async Task AStartOlderThanTheWindowIsNoLongerAnnounced()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        var matchId = await SeedMatchAsync(leagueId, teams[0], teams[1], due: null);
        await MarkLiveAsync(matchId);
        var window = new DiscordNotifyOptions().StartWindow;

        Assert.Single(await PlanAsync(Replays(), Now + window - TimeSpan.FromSeconds(1)));
        Assert.Empty(await PlanAsync(Replays(), Now + window));
    }

    [Fact]
    public async Task APastSeasonsLiveMatchIsNotAnnounced()
    {
        var (oldLeague, oldTeams) = await SeedLeagueAsync(DateTimeOffset.UtcNow.AddDays(1));
        var oldMatch = await SeedMatchAsync(oldLeague, oldTeams[0], oldTeams[1], due: null);
        await MarkLiveAsync(oldMatch);
        await SeedLeagueAsync(DateTimeOffset.UtcNow.AddDays(2));

        Assert.Empty(await PlanAsync(Replays()));
    }

    #endregion

    #region Reminder day

    [Theory]
    [InlineData("2026-12-13T23:59:00Z", "2026-12-12T14:00:00Z")]
    [InlineData("2026-07-12T23:59:00Z", "2026-07-11T13:00:00Z")]
    [InlineData("2026-12-12T20:00:00Z", "2026-12-12T14:00:00Z")]
    [InlineData("2026-12-14T03:00:00Z", "2026-12-12T14:00:00Z")]
    public void TheReminderFallsOnTheLastSaturdayAtNineEastern(string due, string expected)
    {
        var at = DiscordReminderPlanner.ReminderAt(DateTimeOffset.Parse(due), new DiscordNotifyOptions());

        Assert.Equal(DateTimeOffset.Parse(expected), at);
    }

    [Theory]
    [InlineData("2026-12-13T23:59:00Z", "2026-12-07T05:00:00Z")]
    [InlineData("2026-07-12T23:59:00Z", "2026-07-06T04:00:00Z")]
    [InlineData("2026-03-08T23:59:00Z", "2026-03-02T05:00:00Z")]
    [InlineData("2026-11-01T23:59:00Z", "2026-10-26T04:00:00Z")]
    public void TheNoticeFallsOnTheWeeksMondayAtMidnightEastern(string due, string expected)
    {
        var at = DiscordReminderPlanner.NoticeAt(DateTimeOffset.Parse(due), new DiscordNotifyOptions());

        Assert.Equal(DateTimeOffset.Parse(expected), at);
    }

    [Fact]
    public void TheReminderFollowsTheConfiguredDayTimeAndZone()
    {
        var options = new DiscordNotifyOptions
        {
            ReminderDay = DayOfWeek.Friday,
            ReminderTime = new TimeSpan(9, 30, 0),
            TimeZone = "UTC",
        };

        Assert.Equal(
            new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero),
            DiscordReminderPlanner.ReminderAt(SundayDue, options));
    }

    #endregion

    #region Seasons

    [Fact]
    public async Task OnlyTheCurrentSeasonIsAnnounced()
    {
        var (oldLeague, oldTeams) = await SeedLeagueAsync(createdAt: Now.AddDays(1));
        await SeedMatchAsync(oldLeague, oldTeams[0], oldTeams[1], SundayDue);
        await SeedDraftAsync(oldLeague, oldTeams, done: 0, active: [0, 1], Now.AddSeconds(PickSeconds));
        var (current, _) = await SeedLeagueAsync(createdAt: Now.AddDays(2));

        var planned = await PlanAsync(new DiscordNotifyOptions());

        Assert.Empty(planned);
        Assert.NotEqual(oldLeague, current);
    }

    [Fact]
    public async Task AnImportedSeasonIsNeverAnnounced()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue);
        await WithDbAsync(async db =>
        {
            (await db.Leagues.FindAsync(leagueId))!.Imported = true;
            await db.SaveChangesAsync();
        });

        Assert.Empty(await PlanAsync(new DiscordNotifyOptions()));
    }

    [Fact]
    public async Task ASimulatedSeasonIsNeverAnnounced()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        await SeedDraftAsync(leagueId, teams, done: 0, active: [0, 1], Now.AddSeconds(PickSeconds));
        await WithDbAsync(async db =>
        {
            (await db.Leagues.FindAsync(leagueId))!.Simulated = true;
            await db.SaveChangesAsync();
        });

        Assert.Empty(await PlanAsync(new DiscordNotifyOptions()));
    }

    [Fact]
    public async Task ACoachWithoutADiscordIdIsSkipped()
    {
        var (leagueId, teams) = await SeedLeagueAsync();
        await SeedMatchAsync(leagueId, teams[0], teams[1], SundayDue);
        await WithDbAsync(async db =>
        {
            (await db.Teams.FindAsync(teams[1]))!.CoachId = "coach-2";
            await db.SaveChangesAsync();
        });

        var planned = await PlanAsync(new DiscordNotifyOptions());

        Assert.Equal(CoachA, Assert.Single(planned).UserId);
    }

    #endregion

    #region Seeding

    private Task<List<DiscordReminderPlanner.Planned>> PlanAsync(DiscordNotifyOptions options, DateTimeOffset? now = null) =>
        WithDbAsync(db => DiscordReminderPlanner.PlanAsync(db, options, now ?? Now));

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = m_factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task WithDbAsync(Func<AppDbContext, Task> work) =>
        WithDbAsync(async db =>
        {
            await work(db);
            return 0;
        });

    /// <summary>A league newer than the dev seed's, so it is the current season, with three
    /// coaches A, B and C.</summary>
    private Task<(int LeagueId, int[] Teams)> SeedLeagueAsync(DateTimeOffset? createdAt = null) =>
        WithDbAsync(async db =>
        {
            var league = new League
            {
                Name = LeagueName,
                OwnerId = CoachA,
                CreatedAt = createdAt ?? DateTimeOffset.UtcNow.AddDays(1),
                TierRules = [new TierRule { Tier = Tier.S, SlotsPerTeam = SlotsPerTeam }],
            };
            string[] coaches = [CoachA, CoachB, CoachC];
            string[] names = ["Coach A", "Coach B", "Coach C"];
            for (var i = 0; i < coaches.Length; i++)
                league.Teams.Add(new Team { Name = $"Team {names[i]}", CoachId = coaches[i], CoachName = names[i] });
            db.Leagues.Add(league);
            await db.SaveChangesAsync();
            return (league.Id, league.Teams.Select(t => t.Id).ToArray());
        });

    /// <summary>A running snake draft A B C C B A: the first <paramref name="done"/> turns
    /// taken, the <paramref name="active"/> positions on the clock since <see cref="Now"/>.</summary>
    private Task<int> SeedDraftAsync(int leagueId, int[] teams, int done, int[] active, DateTimeOffset? deadline) =>
        WithDbAsync(async db =>
        {
            int[] snake = [0, 1, 2, 2, 1, 0];
            var draft = new Draft { LeagueId = leagueId, State = DraftState.Running, CurrentIndex = done };
            for (var position = 0; position < snake.Length; position++)
            {
                var onClock = active.Contains(position);
                draft.Order.Add(new DraftSlot
                {
                    Position = position,
                    TeamId = teams[snake[position]],
                    Done = position < done,
                    Held = onClock,
                    TurnStartedAt = onClock ? Now : null,
                    PickDeadline = onClock ? deadline : null,
                });
            }
            db.Drafts.Add(draft);
            await db.SaveChangesAsync();
            return draft.Id;
        });

    private Task<int> SeedMatchAsync(int leagueId, int home, int away, DateTimeOffset? due) =>
        WithDbAsync(async db =>
        {
            var match = new Match { LeagueId = leagueId, Week = Week, HomeTeamId = home, AwayTeamId = away, ScheduledFor = due };
            db.Matches.Add(match);
            await db.SaveChangesAsync();
            return match.Id;
        });

    #endregion
}
