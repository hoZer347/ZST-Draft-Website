using System.Collections.Concurrent;
using System.Net.Http.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The bot announces each planned reminder once, across polls and restarts, retries what
/// Discord turned away for now, gives up on what it refused, and drops what stopped being
/// due before it went out.
/// </summary>
public sealed class DiscordRemindersTests : IAsyncLifetime
{
    private const string CoachA = "100000000000000001";
    private const string CoachB = "100000000000000002";
    private const string NoLongerDue = "no longer due";
    private const string DraftChannel = "200000000000000001";
    private const string ReplaysChannel = "200000000000000002";
    private const string Room = "battle-gen9championszstseason4-9";
    private const string LocalStub = "http://127.0.0.1:9/api/v10/";
    private const string RealDiscord = "https://discord.com/api/v10/";
    private const int Week = 1;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(30);

    private static readonly DateTimeOffset Now = new(2026, 12, 8, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Due = new(2026, 12, 13, 23, 59, 0, TimeSpan.Zero);

    private readonly DraftLeagueFactory m_factory = new();
    private readonly FakeClock m_clock = new() { Now = Now };
    private readonly RecordingMessenger m_messenger = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await ((IAsyncLifetime)m_factory).DisposeAsync();

    #region Sending

    [Fact]
    public async Task OffByDefaultNothingIsPlannedOrSent()
    {
        using var host = Host(enabled: false);
        await SeedMatchAsync(host);

        Assert.Equal(0, await RunAsync(host));
        Assert.Empty(m_messenger.Sent);
        Assert.Empty(await RowsAsync(host));
    }

    [Fact]
    public async Task ANonLiveInstanceOnRealDiscordPlansAndSendsNothing()
    {
        using var host = Host(apiBase: RealDiscord);
        await SeedMatchAsync(host);

        Assert.Equal(0, await RunAsync(host));
        Assert.Empty(m_messenger.Sent);
        Assert.Empty(await RowsAsync(host));
    }

    [Fact]
    public async Task EachReminderIsSentOnceAcrossPolls()
    {
        using var host = Host();
        var matchId = await SeedMatchAsync(host);

        Assert.Equal(2, await RunAsync(host));
        Assert.Equal(0, await RunAsync(host));

        Assert.Equal([CoachA, CoachB], m_messenger.Sent.Select(s => s.UserId).Order());
        var rows = await RowsAsync(host);
        Assert.All(rows, r => Assert.Equal(Now, r.SentAt));
        Assert.Contains(rows, r => r.Key.StartsWith($"match:{matchId}:"));
    }

    [Fact]
    public async Task ARestartNeverResendsWhatWentOut()
    {
        using (var host = Host())
        {
            await SeedMatchAsync(host);
            Assert.Equal(2, await RunAsync(host));
        }

        var restarted = new DraftLeagueFactory { DbPath = m_factory.DbPath };
        using var again = Host(restarted);
        Assert.Equal(0, await RunAsync(again));
        Assert.Equal(2, m_messenger.Sent.Count);
    }

    [Fact]
    public async Task TheSaturdayReminderIsItsOwnMessage()
    {
        using var host = Host();
        await SeedMatchAsync(host);
        await RunAsync(host);

        m_clock.Now = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);

        Assert.Equal(2, await RunAsync(host));
        Assert.Equal(2, m_messenger.Sent.Count(s => s.Content.StartsWith("Reminder: ")));
    }

    [Fact]
    public async Task MatchRemindersAreOnlyDmed()
    {
        using var host = Host();
        await SeedMatchAsync(host);
        await RunAsync(host);
        m_clock.Now = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
        await RunAsync(host);

        Assert.Equal(4, m_messenger.Sent.Count);
        Assert.All(m_messenger.Sent, s => Assert.Equal(DiscordDelivery.Dm, s.Delivery));
    }

    #endregion

    #region Failures

    [Fact]
    public async Task ARetryWaitsOutItsBackoffAndGivesUpAfterTheLastAttempt()
    {
        using var host = Host();
        await SeedMatchAsync(host, coachB: "coach-b");
        m_messenger.Respond = _ => new DiscordSendResult(DiscordSendOutcome.Retry, "busy");

        Assert.Equal(0, await RunAsync(host));
        var row = Assert.Single(await RowsAsync(host));
        Assert.Equal(1, row.Attempts);
        Assert.Equal(Now + FirstBackoff, row.NextAttemptAt);

        m_clock.Now = Now + FirstBackoff - TimeSpan.FromSeconds(1);
        await RunAsync(host);
        Assert.Single(m_messenger.Sent);

        m_clock.Now = Now + FirstBackoff;
        await RunAsync(host);
        row = Assert.Single(await RowsAsync(host));
        Assert.Equal(2, row.Attempts);
        Assert.Equal(m_clock.Now + FirstBackoff * 2, row.NextAttemptAt);

        m_clock.Now = row.NextAttemptAt!.Value;
        await RunAsync(host);
        row = Assert.Single(await RowsAsync(host));
        Assert.Equal(MaxAttempts, row.Attempts);
        Assert.NotNull(row.FailureReason);
        Assert.Null(row.SentAt);

        m_clock.Now = m_clock.Now.AddHours(1);
        await RunAsync(host);
        Assert.Equal(MaxAttempts, m_messenger.Sent.Count);
    }

    [Fact]
    public async Task DiscordsRetryAfterWinsOverTheBackoff()
    {
        using var host = Host();
        await SeedMatchAsync(host, coachB: "coach-b");
        var wait = TimeSpan.FromSeconds(5);
        m_messenger.Respond = _ => new DiscordSendResult(DiscordSendOutcome.Retry, "rate limited", wait);

        await RunAsync(host);

        Assert.Equal(Now + wait, Assert.Single(await RowsAsync(host)).NextAttemptAt);
    }

    [Fact]
    public async Task ARefusalIsRecordedAndNeverRetried()
    {
        using var host = Host();
        await SeedMatchAsync(host, coachB: "coach-b");
        m_messenger.Respond = _ => new DiscordSendResult(DiscordSendOutcome.Failed, "Missing Access");

        await RunAsync(host);
        m_clock.Now = Now.AddHours(1);
        await RunAsync(host);

        Assert.Single(m_messenger.Sent);
        var row = Assert.Single(await RowsAsync(host));
        Assert.Equal("Missing Access", row.FailureReason);
        Assert.Null(row.SentAt);
    }

    [Fact]
    public async Task AMatchPlayedBeforeTheRetryIsDropped()
    {
        using var host = Host();
        var matchId = await SeedMatchAsync(host, coachB: "coach-b");
        m_messenger.Respond = _ => new DiscordSendResult(DiscordSendOutcome.Retry, "busy");
        await RunAsync(host);

        await WithDbAsync(host, async db =>
        {
            (await db.Matches.FindAsync(matchId))!.Result = MatchResult.HomeWin;
            await db.SaveChangesAsync();
        });
        m_clock.Now = Now.AddHours(1);
        await RunAsync(host);

        Assert.Single(m_messenger.Sent);
        Assert.Equal(NoLongerDue, Assert.Single(await RowsAsync(host)).FailureReason);
    }

    [Fact]
    public async Task AThrowingMessengerNeverStopsTheService()
    {
        using var host = Host();
        await SeedMatchAsync(host, coachB: "coach-b");
        m_messenger.Respond = _ => throw new HttpRequestException("offline");

        await host.Services.GetRequiredService<DiscordReminders>().StartAsync(CancellationToken.None);
        await host.Services.GetRequiredService<DiscordReminders>().StopAsync(CancellationToken.None);

        m_messenger.Respond = _ => new DiscordSendResult(DiscordSendOutcome.Sent);
        m_clock.Now = Now.AddHours(1);
        Assert.Equal(1, await RunAsync(host));
    }

    #endregion

    #region Match starts

    private static Task MarkLiveAsync(WebApplicationFactory<Program> host, int matchId) =>
        WithDbAsync(host, async db =>
        {
            var match = (await db.Matches.FindAsync(matchId))!;
            match.LiveBattleRoom = Room;
            match.LiveBattleStartedAt = Now;
            await db.SaveChangesAsync();
        });

    [Fact]
    public async Task ALiveMatchIsAnnouncedInTheReplaysChannelOnceAcrossPollsAndRestarts()
    {
        using (var host = Host())
        {
            var matchId = await MarkLiveMatchAsync(host);
            await RunAsync(host);
            await RunAsync(host);
            Assert.Contains(await RowsAsync(host), r => r.Key == $"start:{matchId}" && r.SentAt == Now);
        }

        var restarted = new DraftLeagueFactory { DbPath = m_factory.DbPath };
        using var again = Host(restarted);
        await RunAsync(again);

        var (channelId, content) = Assert.Single(m_messenger.Announced);
        Assert.Equal(ReplaysChannel, channelId);
        Assert.EndsWith($"Watch live: https://play.loomhozer.ca/{Room}", content);
        Assert.DoesNotContain(m_messenger.Sent, s => s.Content == content);
    }

    [Fact]
    public async Task ANonLiveInstanceOnRealDiscordAnnouncesNothing()
    {
        using var host = Host(apiBase: RealDiscord);
        await MarkLiveMatchAsync(host);

        await RunAsync(host);

        Assert.Empty(m_messenger.Announced);
        Assert.Empty(await RowsAsync(host));
    }

    [Fact]
    public async Task AnAnnouncementStillOwedWhenTheMatchIsRecordedIsDropped()
    {
        using var host = Host();
        var matchId = await MarkLiveMatchAsync(host);
        m_messenger.RespondAnnounce = _ => new DiscordSendResult(DiscordSendOutcome.Retry, "busy");
        await RunAsync(host);

        await WithDbAsync(host, async db =>
        {
            (await db.Matches.FindAsync(matchId))!.Result = MatchResult.HomeWin;
            await db.SaveChangesAsync();
        });
        m_messenger.RespondAnnounce = _ => new DiscordSendResult(DiscordSendOutcome.Sent);
        m_clock.Now = Now + FirstBackoff;
        await RunAsync(host);

        var row = Assert.Single(await RowsAsync(host), r => r.Key == $"start:{matchId}");
        Assert.Null(row.SentAt);
        Assert.Equal(NoLongerDue, row.FailureReason);
        Assert.Single(m_messenger.Announced);
    }

    private static async Task<int> MarkLiveMatchAsync(WebApplicationFactory<Program> host)
    {
        var matchId = await SeedMatchAsync(host);
        await MarkLiveAsync(host, matchId);
        return matchId;
    }

    #endregion

    #region Draft

    [Fact]
    public async Task StartingADraftAnnouncesTheTurnsOnTheClock()
    {
        using var host = Host();
        string[] coaches = [CoachA, CoachB, "100000000000000003"];
        foreach (var coach in coaches)
            await m_factory.SignedInAsAsync(coach);
        var admin = await m_factory.SignedInAsAsync("admin", admin: true);
        var drafts = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/drafts");
        var draftId = drafts.EnumerateArray().First().GetProperty("id").GetInt32();
        foreach (var coach in coaches)
        {
            var client = await m_factory.SignedInAsAsync(coach);
            (await client.PostAsync($"/api/drafts/{draftId}/ready", null)).EnsureSuccessStatusCode();
        }
        (await admin.PostAsync($"/api/admin/drafts/{draftId}/start", null)).EnsureSuccessStatusCode();
        m_clock.Now = DateTimeOffset.UtcNow;

        var sent = await RunAsync(host);

        Assert.Equal(DraftEngineWindow, sent);
        Assert.NotEmpty(await WithDbAsync(host, db => db.Matches.Where(m => m.ScheduledFor != null).ToListAsync()));
        Assert.All(m_messenger.Sent, s => Assert.Equal("Your pick is up!\n[zst.loomhozer.ca](<https://zst.loomhozer.ca/?tab=draft>)", s.Content));
        Assert.All(m_messenger.Sent, s => Assert.Equal(DiscordDelivery.Channel, s.Delivery));
        Assert.All(m_messenger.Sent, s => Assert.Equal(DraftChannel, s.ChannelId));
        Assert.Equal(DraftEngineWindow, m_messenger.Sent.Select(s => s.UserId).Distinct().Count());
    }

    private const int DraftEngineWindow = 2;

    #endregion

    #region Host

    private WebApplicationFactory<Program> Host(bool enabled = true, string apiBase = LocalStub) => Host(m_factory, enabled, apiBase);

    /// <summary>The app with sending switched on or off, the clock and messenger swapped for
    /// the test's, and no hosted services polling behind the test's back.</summary>
    private WebApplicationFactory<Program> Host(DraftLeagueFactory factory, bool enabled = true, string apiBase = LocalStub) =>
        factory.WithWebHostBuilder(b =>
        {
            b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Discord:Notify:Enabled"] = enabled.ToString(),
                ["Discord:ApiBase"] = apiBase,
                ["Discord:Notify:MaxAttempts"] = MaxAttempts.ToString(),
                ["Discord:Notify:ChannelId"] = DraftChannel,
                ["Discord:Notify:ReplaysChannelId"] = ReplaysChannel,
            }));
            b.ConfigureTestServices(s =>
            {
                foreach (var hosted in s.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                    s.Remove(hosted);
                s.RemoveAll<TimeProvider>();
                s.AddSingleton<TimeProvider>(m_clock);
                s.RemoveAll<IDiscordMessenger>();
                s.AddSingleton<IDiscordMessenger>(m_messenger);
            });
        });

    private static Task<int> RunAsync(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<DiscordReminders>().RunOnceAsync();

    private static async Task<List<DiscordReminder>> RowsAsync(WebApplicationFactory<Program> host)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().DiscordReminders.AsNoTracking().ToListAsync();
    }

    private static async Task<T> WithDbAsync<T>(WebApplicationFactory<Program> host, Func<AppDbContext, Task<T>> work)
    {
        using var scope = host.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static Task WithDbAsync(WebApplicationFactory<Program> host, Func<AppDbContext, Task> work) =>
        WithDbAsync(host, async db =>
        {
            await work(db);
            return 0;
        });

    /// <summary>The current season with one pending week-one match between A and B, due this
    /// Sunday, so its week has started at <see cref="Now"/>.</summary>
    private static Task<int> SeedMatchAsync(WebApplicationFactory<Program> host, string coachB = CoachB) =>
        WithDbAsync(host, async db =>
        {
            var league = new League { Name = "ZST Test", OwnerId = CoachA, CreatedAt = DateTimeOffset.UtcNow.AddDays(1) };
            var home = new Team { Name = "Team A", CoachId = CoachA, CoachName = "Coach A" };
            var away = new Team { Name = "Team B", CoachId = coachB, CoachName = "Coach B" };
            league.Teams.AddRange([home, away]);
            db.Drafts.Add(new Draft { League = league, State = DraftState.Complete });
            var match = new Match { Week = Week, HomeTeam = home, AwayTeam = away, ScheduledFor = Due };
            league.Matches.Add(match);
            db.Leagues.Add(league);
            await db.SaveChangesAsync();
            return match.Id;
        });

    #endregion

    #region Fakes

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingMessenger : IDiscordMessenger
    {
        public readonly ConcurrentQueue<(string UserId, string Content, DiscordDelivery Delivery, string? ChannelId)> Sent = new();

        public readonly ConcurrentQueue<(string? ChannelId, string Content)> Announced = new();

        public Func<string, DiscordSendResult> Respond { get; set; } = _ => new DiscordSendResult(DiscordSendOutcome.Sent);

        public Task<DiscordSendResult> SendAsync(
            string userId,
            string content,
            DiscordDelivery delivery,
            string? channelId,
            CancellationToken ct = default)
        {
            Sent.Enqueue((userId, content, delivery, channelId));
            return Task.FromResult(Respond(userId));
        }

        public Func<string?, DiscordSendResult> RespondAnnounce { get; set; } = _ => new DiscordSendResult(DiscordSendOutcome.Sent);

        public Task<DiscordSendResult> AnnounceAsync(string? channelId, string content, CancellationToken ct = default)
        {
            Announced.Enqueue((channelId, content));
            return Task.FromResult(RespondAnnounce(channelId));
        }
    }

    #endregion
}
