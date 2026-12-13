using System.Net;
using System.Text;
using System.Text.Json;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraftLeague.Web.Tests;

/// <summary>
/// How a reminder reaches Discord: a ping in the league channel, a DM, or a DM falling back to
/// the channel, and how each answer Discord gives is read as sent, retry later or give up.
/// </summary>
public sealed class DiscordMessengerTests
{
    private const string ApiBase = "http://127.0.0.1:9/api/v10/";
    private const string RealDiscord = "https://discord.com/api/v10/";
    private const string BotToken = "test-bot-token";
    private const string Coach = "100000000000000001";
    private const string ChannelId = "200000000000000001";
    private const string DmChannelId = "300000000000000001";
    private const string Content = "Your pick is up!";
    private const string OpenDm = "/api/v10/users/@me/channels";
    private const int DmsClosedCode = 50007;
    private const double RetryAfterSeconds = 2.5;

    private readonly StubDiscord m_discord = new();

    #region Channel

    [Fact]
    public async Task TheChannelPostPingsTheCoachAndOnlyThem()
    {
        var result = await SendAsync();

        Assert.Equal(DiscordSendOutcome.Sent, result.Outcome);
        var post = Assert.Single(m_discord.Requests);
        Assert.Equal($"/api/v10/channels/{ChannelId}/messages", post.Path);
        Assert.Equal($"Bot {BotToken}", post.Authorization);
        Assert.Equal($"<@{Coach}>, {Content}", post.Body.GetProperty("content").GetString());
        Assert.Equal([Coach], post.Body.GetProperty("allowed_mentions").GetProperty("users").EnumerateArray().Select(u => u.GetString()));
    }

    [Fact]
    public void SendingIsOffByDefault()
    {
        Assert.False(new DiscordNotifyOptions().Enabled);
    }

    [Theory]
    [InlineData(DiscordReminderKind.PickUp, DiscordDelivery.Channel)]
    [InlineData(DiscordReminderKind.MatchUpcoming, DiscordDelivery.Dm)]
    [InlineData(DiscordReminderKind.MatchSaturday, DiscordDelivery.Dm)]
    public void DraftTurnsArePostedAndMatchesAreDmedByDefault(DiscordReminderKind kind, DiscordDelivery expected)
    {
        Assert.Equal(expected, new DiscordNotifyOptions().DeliveryFor(kind));
    }

    [Fact]
    public void EachKindFollowsItsOwnDeliverySetting()
    {
        var options = new DiscordNotifyOptions { PickDelivery = DiscordDelivery.Dm, MatchDelivery = DiscordDelivery.Channel };

        Assert.Equal(DiscordDelivery.Dm, options.DeliveryFor(DiscordReminderKind.PickUp));
        Assert.Equal(DiscordDelivery.Channel, options.DeliveryFor(DiscordReminderKind.MatchSaturday));
    }

    [Fact]
    public async Task NoChannelIdIsAFailureWithoutACall()
    {
        var result = await SendAsync(channelId: null);

        Assert.Equal(DiscordSendOutcome.Failed, result.Outcome);
        Assert.Equal("no channel id", result.Error);
        Assert.Empty(m_discord.Requests);
    }

    [Fact]
    public async Task NoBotTokenIsAFailureWithoutACall()
    {
        var result = await SendAsync(token: "");

        Assert.Equal(DiscordSendOutcome.Failed, result.Outcome);
        Assert.Empty(m_discord.Requests);
    }

    [Theory]
    [InlineData(DiscordDelivery.Channel)]
    [InlineData(DiscordDelivery.Dm)]
    public async Task ANonLiveProcessNeverMessagesRealDiscord(DiscordDelivery delivery)
    {
        var result = await SendAsync(delivery: delivery, apiBase: RealDiscord);

        Assert.Equal(DiscordSendOutcome.Failed, result.Outcome);
        Assert.Empty(m_discord.Requests);
    }

    [Theory]
    [InlineData(RealDiscord, "C:/League/server/run/DraftLeagueLive.exe", true)]
    [InlineData(RealDiscord, "C:/League/server/bin/Debug/net9.0/DraftLeague.Web.exe", false)]
    [InlineData(RealDiscord, "C:/Program Files/dotnet/dotnet.exe", false)]
    [InlineData(RealDiscord, null, false)]
    [InlineData(ApiBase, "C:/League/server/bin/Debug/net9.0/DraftLeague.Web.exe", true)]
    [InlineData("http://localhost:5197/api/v10/", null, true)]
    public void OnlyTheLiveProcessOrALocalStubMaySend(string apiBase, string? processPath, bool expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Discord:ApiBase"] = apiBase })
            .Build();

        Assert.Equal(expected, DiscordApi.MaySend(config, processPath));
    }


    #endregion

    #region Direct messages

    [Fact]
    public async Task ADmOpensTheChannelThenPostsInIt()
    {
        var result = await SendAsync(delivery: DiscordDelivery.Dm);

        Assert.Equal(DiscordSendOutcome.Sent, result.Outcome);
        Assert.Equal(2, m_discord.Requests.Count);
        Assert.Equal(OpenDm, m_discord.Requests[0].Path);
        Assert.Equal(Coach, m_discord.Requests[0].Body.GetProperty("recipient_id").GetString());
        Assert.Equal($"/api/v10/channels/{DmChannelId}/messages", m_discord.Requests[1].Path);
        Assert.Equal(Content, m_discord.Requests[1].Body.GetProperty("content").GetString());
    }

    [Fact]
    public async Task ClosedDmsAreAFailure()
    {
        m_discord.Respond = r => r.Path == OpenDm ? DmsClosed() : null;

        var result = await SendAsync(delivery: DiscordDelivery.Dm);

        Assert.Equal(DiscordSendOutcome.Failed, result.Outcome);
        Assert.Equal("DMs closed", result.Error);
    }

    [Fact]
    public async Task ClosedDmsNeverPostInAChannel()
    {
        m_discord.Respond = r => r.Path == OpenDm ? DmsClosed() : null;

        await SendAsync(delivery: new DiscordNotifyOptions().DeliveryFor(DiscordReminderKind.MatchSaturday));

        Assert.DoesNotContain(m_discord.Requests, r => r.Path.StartsWith("/api/v10/channels/"));
    }

    #endregion

    #region Answers

    [Fact]
    public async Task ARateLimitIsARetryAfterDiscordsWait()
    {
        m_discord.Respond = _ => Json(
            HttpStatusCode.TooManyRequests,
            $"{{\"message\":\"You are being rate limited.\",\"retry_after\":{RetryAfterSeconds}}}");

        var result = await SendAsync();

        Assert.Equal(DiscordSendOutcome.Retry, result.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(RetryAfterSeconds), result.RetryAfter);
    }

    [Fact]
    public async Task AServerErrorIsARetry()
    {
        m_discord.Respond = _ => Json(HttpStatusCode.BadGateway, "{}");

        Assert.Equal(DiscordSendOutcome.Retry, (await SendAsync()).Outcome);
    }

    [Fact]
    public async Task AnUnreachableDiscordIsARetry()
    {
        m_discord.Respond = _ => throw new HttpRequestException("no route");

        Assert.Equal(DiscordSendOutcome.Retry, (await SendAsync()).Outcome);
    }

    [Fact]
    public async Task MissingAccessIsAFailureNamingDiscordsError()
    {
        m_discord.Respond = _ => Json(HttpStatusCode.Forbidden, "{\"message\":\"Missing Access\",\"code\":50001}");

        var result = await SendAsync();

        Assert.Equal(DiscordSendOutcome.Failed, result.Outcome);
        Assert.Contains("Missing Access", result.Error);
        Assert.Contains("50001", result.Error);
    }

    #endregion

    #region Announcements

    private const string Announcement = "Week 1 of ZST: **Coach A** vs **Coach B** has started. Watch live: https://play.loomhozer.ca/battle-x-1";

    [Fact]
    public async Task AnAnnouncementIsPostedToTheChannelWithNoPings()
    {
        var result = await AnnounceAsync();

        Assert.Equal(DiscordSendOutcome.Sent, result.Outcome);
        var post = Assert.Single(m_discord.Requests);
        Assert.Equal($"/api/v10/channels/{ChannelId}/messages", post.Path);
        Assert.Equal($"Bot {BotToken}", post.Authorization);
        Assert.Equal(Announcement, post.Body.GetProperty("content").GetString());
        Assert.Empty(post.Body.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray());
    }

    [Fact]
    public async Task AnAnnouncementWithNoChannelFailsWithoutCallingDiscord()
    {
        var result = await AnnounceAsync(channelId: " ");

        Assert.Equal(DiscordSendOutcome.Failed, result.Outcome);
        Assert.Equal("no channel id", result.Error);
        Assert.Empty(m_discord.Requests);
    }

    [Fact]
    public async Task ANonLiveProcessNeverAnnouncesOnRealDiscord()
    {
        var result = await AnnounceAsync(apiBase: RealDiscord);

        Assert.Equal(DiscordSendOutcome.Failed, result.Outcome);
        Assert.Empty(m_discord.Requests);
    }

    [Fact]
    public async Task AnAnnouncementDiscordIsBusyForIsRetried()
    {
        m_discord.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var result = await AnnounceAsync();

        Assert.Equal(DiscordSendOutcome.Retry, result.Outcome);
    }

    private Task<DiscordSendResult> AnnounceAsync(string? channelId = ChannelId, string apiBase = ApiBase)
        => Messenger(BotToken, apiBase).AnnounceAsync(channelId, Announcement);

    #endregion

    #region Stubs

    private Task<DiscordSendResult> SendAsync(
        DiscordDelivery delivery = DiscordDelivery.Channel,
        string token = BotToken,
        string? channelId = ChannelId,
        string apiBase = ApiBase)
        => Messenger(token, apiBase).SendAsync(Coach, Content, delivery, channelId);

    private DiscordMessenger Messenger(string token, string apiBase)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Discord:BotToken"] = token,
                ["Discord:ApiBase"] = apiBase,
            })
            .Build();
        return new DiscordMessenger(
            new StubFactory(m_discord),
            config,
            NullLogger<DiscordMessenger>.Instance);
    }

    private static HttpResponseMessage DmsClosed() =>
        Json(HttpStatusCode.Forbidden, $"{{\"message\":\"Cannot send messages to this user\",\"code\":{DmsClosedCode}}}");

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record Seen(string Path, string? Authorization, JsonElement Body);

    private sealed class StubDiscord : HttpMessageHandler
    {
        public readonly List<Seen> Requests = [];

        public Func<Seen, HttpResponseMessage?> Respond { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null
                ? default
                : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement.Clone();
            var seen = new Seen(request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), body);
            lock (Requests)
                Requests.Add(seen);

            return Respond(seen) ?? (seen.Path == OpenDm
                ? Json(HttpStatusCode.OK, $"{{\"id\":\"{DmChannelId}\"}}")
                : Json(HttpStatusCode.OK, "{\"id\":\"1\"}"));
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    #endregion
}
