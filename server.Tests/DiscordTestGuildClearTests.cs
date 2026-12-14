using System.Net;
using System.Text;
using System.Text.Json;
using DraftLeague.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The test guild clear: it refuses, without a single request, on a live run, a run pointed at real
/// Discord, a non-development run or any guild other than the configured test guild, and on a test
/// run it deletes the bot's own messages in every channel and thread of that guild, bulk deleting
/// what Discord allows.
/// </summary>
public sealed class DiscordTestGuildClearTests
{
    private const string ApiBase = "http://127.0.0.1:9/api/v10/";
    private const string RealDiscord = "https://discord.com/api/v10/";
    private const string BotToken = "test-bot-token";
    private const string BotUser = "800000000000000001";
    private const string CoachUser = "800000000000000002";
    private const string TestGuild = "500000000000000001";
    private const string TestGuildName = "Draft League Test";
    private const string LiveGuild = "500000000000000002";
    private const string LiveGuildName = "The Real League";
    private const string General = "600000000000000001";
    private const string Voice = "600000000000000002";
    private const string Category = "600000000000000003";
    private const string Forum = "600000000000000004";
    private const string LiveChannel = "600000000000000009";
    private const string Thread = "700000000000000001";
    private const string ArchivedThread = "700000000000000002";
    private const string DemoProcess = @"C:\demo\server\DraftLeague.Web.exe";
    private const string LiveProcess = @"C:\league\server\run\DraftLeagueLive.exe";
    private const string Development = "Development";
    private const string Production = "Production";
    private const string Prefix = "/api/v10/";
    private const int TextType = 0;
    private const int VoiceType = 2;
    private const int CategoryType = 4;
    private const int ForumType = 15;
    private const int MissingPermissionsCode = 50013;
    private const long DiscordEpochMilliseconds = 1420070400000;
    private const int SnowflakeShift = 22;
    private const double RetryAfterSeconds = 0.01;

    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly StubDiscord m_discord = new();

    #region Guards

    [Theory]
    [InlineData(LiveProcess, ApiBase, Development, "live process")]
    [InlineData(LiveProcess, RealDiscord, Production, "not a development run")]
    [InlineData(DemoProcess, RealDiscord, Development, "not on this machine")]
    [InlineData(DemoProcess, "", Development, "not on this machine")]
    [InlineData(DemoProcess, ApiBase, Production, "not a development run")]
    public async Task ALiveOrNonTestRunNeverSendsARequest(string processPath, string apiBase, string environment, string reason)
    {
        SeedGuild();

        var report = await Clear(processPath: processPath, apiBase: apiBase, environment: environment);

        Assert.Contains(reason, report.Refused);
        Assert.Empty(m_discord.Requests);
    }

    [Theory]
    [InlineData(null, TestGuildName, BotToken)]
    [InlineData("", TestGuildName, BotToken)]
    [InlineData("not-a-snowflake", TestGuildName, BotToken)]
    [InlineData(TestGuild, null, BotToken)]
    [InlineData(TestGuild, "", BotToken)]
    [InlineData(TestGuild, TestGuildName, "")]
    public async Task AnUncertainTestGuildOrMissingTokenNeverSendsARequest(string? guildId, string? guildName, string token)
    {
        SeedGuild();

        var report = await Clear(guildId: guildId, guildName: guildName, token: token);

        Assert.NotNull(report.Refused);
        Assert.Empty(m_discord.Requests);
    }

    [Fact]
    public async Task AGuildWhoseNameIsNotTheTestGuildsIsLeftAlone()
    {
        SeedGuild(name: LiveGuildName);

        var report = await Clear();

        Assert.Contains("is not the test guild", report.Refused);
        var only = Assert.Single(m_discord.Requests);
        Assert.Equal($"{Prefix}guilds/{TestGuild}", only.Path);
    }

    [Fact]
    public async Task ConfiguringTheLiveGuildsIdUnderTheTestGuildsNameIsRefused()
    {
        SeedGuild(id: LiveGuild, name: LiveGuildName);

        var report = await Clear(guildId: LiveGuild);

        Assert.NotNull(report.Refused);
        Assert.DoesNotContain(m_discord.Requests, r => r.Method != HttpMethod.Get.Method);
    }

    [Fact]
    public async Task AReplyNamingAnotherGuildsIdIsRefused()
    {
        SeedGuild(id: LiveGuild);

        var report = await Clear();

        Assert.NotNull(report.Refused);
        Assert.Single(m_discord.Requests);
    }

    [Fact]
    public async Task AChannelTheListingSaysBelongsToAnotherGuildIsNeverTouched()
    {
        SeedGuild();
        m_discord.Channels.Add(Channel(LiveChannel, TextType, LiveGuild));
        m_discord.Channels.Add(Channel(Voice, VoiceType, null));
        m_discord.Messages[LiveChannel] = [Snowflake(Now.AddMinutes(-1))];
        m_discord.Messages[Voice] = [Snowflake(Now.AddMinutes(-1))];

        await Clear();

        Assert.DoesNotContain(m_discord.Requests, r => r.Path.Contains(LiveChannel) || r.Path.Contains(Voice));
    }

    #endregion

    #region Clearing

    [Fact]
    public async Task RecentMessagesAreBulkDeletedAndOldOnesOneAtATime()
    {
        SeedGuild();
        var recent = Enumerable.Range(0, 3).Select(i => Snowflake(Now.AddHours(-i - 1), i)).ToList();
        var old = Snowflake(Now.AddDays(-20));
        m_discord.Messages[General] = [.. recent, old];

        var report = await Clear();

        Assert.Null(report.Refused);
        Assert.Equal(4, report.Deleted);
        Assert.Equal(0, report.Left);
        var bulk = Assert.Single(m_discord.Requests, r => r.Path.EndsWith("/bulk-delete"));
        Assert.Equal(recent, bulk.Body.GetProperty("messages").EnumerateArray().Select(e => e.GetString()));
        var single = Assert.Single(m_discord.Requests, r => r.Method == HttpMethod.Delete.Method);
        Assert.Equal($"{Prefix}channels/{General}/messages/{old}", single.Path);
        Assert.All(m_discord.Requests, r => Assert.Equal($"Bot {BotToken}", r.Authorization));
    }

    [Fact]
    public async Task AMessageJustInsideFourteenDaysIsDeletedSingly()
    {
        SeedGuild();
        var edge = Snowflake(Now.AddDays(-14).AddMinutes(30));
        var fresh = Snowflake(Now.AddMinutes(-5));
        m_discord.Messages[General] = [fresh, edge];

        await Clear();

        Assert.DoesNotContain(m_discord.Requests, r => r.Path.EndsWith("/bulk-delete"));
        Assert.Equal(2, m_discord.Requests.Count(r => r.Method == HttpMethod.Delete.Method));
    }

    [Fact]
    public async Task OnlyTheBotsOwnMessagesAreDeleted()
    {
        SeedGuild();
        var own = Snowflake(Now.AddDays(-20), 1);
        var coach = Snowflake(Now.AddDays(-21), 2);
        m_discord.Messages[General] = [own, coach];
        m_discord.Authors[coach] = CoachUser;

        var report = await Clear();

        Assert.Equal(1, report.Deleted);
        var single = Assert.Single(m_discord.Requests, r => r.Method == HttpMethod.Delete.Method);
        Assert.EndsWith(own, single.Path);
    }

    [Fact]
    public async Task WithoutManageMessagesItFallsBackToSingleDeletes()
    {
        SeedGuild();
        var first = Snowflake(Now.AddHours(-1), 1);
        var second = Snowflake(Now.AddHours(-2), 2);
        m_discord.Messages[General] = [first, second];
        m_discord.Respond = seen => seen.Path.EndsWith("/bulk-delete")
            ? Json(HttpStatusCode.Forbidden, $"{{\"code\":{MissingPermissionsCode}}}")
            : null;

        var report = await Clear();

        Assert.Equal(2, report.Deleted);
        Assert.Equal(2, m_discord.Requests.Count(r => r.Method == HttpMethod.Delete.Method));
    }

    [Fact]
    public async Task ABotThatCannotTellWhoItIsDeletesNothing()
    {
        SeedGuild();
        m_discord.Messages[General] = [Snowflake(Now.AddMinutes(-1))];
        m_discord.Respond = seen => seen.Path.EndsWith("/users/@me") ? Json(HttpStatusCode.Unauthorized, "{}") : null;

        var report = await Clear();

        Assert.Equal("could not tell which user the bot is", report.Refused);
        Assert.DoesNotContain(m_discord.Requests, r => r.Method != HttpMethod.Get.Method);
    }

    [Fact]
    public async Task ARateLimitedDeleteWaitsAndRetries()
    {
        SeedGuild();
        var message = Snowflake(Now.AddDays(-30));
        m_discord.Messages[General] = [message];
        var limited = false;
        m_discord.Respond = seen =>
        {
            if (seen.Method != HttpMethod.Delete.Method || limited) return null;
            limited = true;
            return Json(HttpStatusCode.TooManyRequests, $"{{\"retry_after\":{RetryAfterSeconds}}}");
        };

        var report = await Clear();

        Assert.Equal(1, report.Deleted);
        Assert.Equal(2, m_discord.Requests.Count(r => r.Method == HttpMethod.Delete.Method));
    }

    [Fact]
    public async Task EveryMessageChannelAndThreadIsEmptiedButCategoriesAreSkipped()
    {
        SeedGuild();
        m_discord.Channels.Add(Channel(Voice, VoiceType, TestGuild));
        m_discord.Channels.Add(Channel(Category, CategoryType, TestGuild));
        m_discord.Channels.Add(Channel(Forum, ForumType, TestGuild));
        m_discord.ActiveThreads.Add(Channel(Thread, TextType, TestGuild));
        m_discord.ArchivedThreads[Forum] = [Channel(ArchivedThread, TextType, TestGuild)];
        foreach (var channel in new[] { General, Voice, Thread, ArchivedThread })
            m_discord.Messages[channel] = [Snowflake(Now.AddDays(-30))];

        var report = await Clear();

        Assert.Equal(4, report.Channels);
        Assert.Equal(4, report.Deleted);
        Assert.DoesNotContain(m_discord.Requests, r => r.Path.Contains($"channels/{Category}/messages"));
        Assert.DoesNotContain(m_discord.Requests, r => r.Path.Contains($"channels/{Forum}/messages"));
    }

    [Fact]
    public async Task MessagesArePagedUntilTheChannelIsExhausted()
    {
        SeedGuild();
        var many = Enumerable.Range(0, 150).Select(i => Snowflake(Now.AddMinutes(-i - 1), i)).ToList();
        m_discord.Messages[General] = many;

        var report = await Clear();

        Assert.Equal(150, report.Deleted);
        Assert.Equal(2, m_discord.Requests.Count(r => r.Path.EndsWith("/bulk-delete")));
    }

    [Fact]
    public async Task AChannelListingThatIsNotAListIsRefusedInsteadOfThrowing()
    {
        SeedGuild();
        m_discord.Respond = seen => seen.Path.EndsWith("/channels") ? Json(new { channels = Array.Empty<object>() }) : null;

        var report = await Clear();

        Assert.StartsWith("could not list channels", report.Refused);
        Assert.DoesNotContain(m_discord.Requests, r => r.Method != HttpMethod.Get.Method);
    }

    [Fact]
    public async Task AMessagePageThatIsNotAListSkipsTheChannelInsteadOfThrowing()
    {
        SeedGuild();
        m_discord.Messages[General] = [Snowflake(Now.AddMinutes(-1))];
        m_discord.Respond = seen => seen.Path.EndsWith("/messages") ? Json(new { message = "odd" }) : null;

        var report = await Clear();

        Assert.Null(report.Refused);
        Assert.Equal(0, report.Channels);
        Assert.DoesNotContain(m_discord.Requests, r => r.Method != HttpMethod.Get.Method);
    }

    [Fact]
    public async Task AFailedLaterPageStillDeletesWhatWasListed()
    {
        SeedGuild();
        var many = Enumerable.Range(0, 150).Select(i => Snowflake(Now.AddMinutes(-i - 1), i)).ToList();
        m_discord.Messages[General] = many;
        m_discord.Respond = seen => seen.Path.EndsWith("/messages") && seen.Query.Contains("before=")
            ? Json(HttpStatusCode.InternalServerError, "{}")
            : null;

        var report = await Clear();

        Assert.Equal(100, report.Deleted);
        Assert.Single(m_discord.Requests, r => r.Path.EndsWith("/bulk-delete"));
    }

    [Fact]
    public void TheServerRunsTheClearAtStartup()
    {
        using var factory = new DraftLeagueFactory();

        Assert.Single(factory.Services.GetServices<IHostedService>().OfType<DiscordTestGuildClear>());
    }

    #endregion

    #region Helpers

    private Task<DiscordGuildClearReport> Clear(
        string? processPath = DemoProcess,
        string apiBase = ApiBase,
        string environment = Development,
        string? guildId = TestGuild,
        string? guildName = TestGuildName,
        string token = BotToken)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Discord:BotToken"] = token,
                ["Discord:ApiBase"] = apiBase,
                ["Discord:TestGuild:Id"] = guildId,
                ["Discord:TestGuild:Name"] = guildName,
            })
            .Build();
        var clear = new DiscordTestGuildClear(
            new StubFactory(m_discord),
            config,
            new StubEnvironment(environment),
            new FixedClock(Now),
            NullLogger<DiscordTestGuildClear>.Instance);
        return clear.ClearAsync(processPath, CancellationToken.None);
    }

    private void SeedGuild(string id = TestGuild, string name = TestGuildName)
    {
        m_discord.Guild = new { id, name };
        m_discord.Channels.Add(Channel(General, TextType, TestGuild));
    }

    private static Dictionary<string, object?> Channel(string id, int type, string? guildId)
        => new() { ["id"] = id, ["type"] = type, ["guild_id"] = guildId };

    private static string Snowflake(DateTimeOffset at, int sequence = 0)
        => (((ulong)(at.ToUnixTimeMilliseconds() - DiscordEpochMilliseconds) << SnowflakeShift) | (ulong)sequence).ToString();

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Json(object body) => Json(HttpStatusCode.OK, JsonSerializer.Serialize(body));

    private sealed record Seen(string Method, string Path, string Query, string? Authorization, JsonElement Body);

    private sealed class StubDiscord : HttpMessageHandler
    {
        private const int PageSize = 100;

        public readonly List<Seen> Requests = [];
        public readonly List<Dictionary<string, object?>> Channels = [];
        public readonly List<Dictionary<string, object?>> ActiveThreads = [];
        public readonly Dictionary<string, List<Dictionary<string, object?>>> ArchivedThreads = [];
        public readonly Dictionary<string, List<string>> Messages = [];
        public readonly Dictionary<string, string> Authors = [];

        public object? Guild { get; set; }

        public Func<Seen, HttpResponseMessage?> Respond { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null
                ? default
                : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement.Clone();
            var uri = request.RequestUri!;
            var seen = new Seen(request.Method.Method, uri.AbsolutePath, uri.Query, request.Headers.Authorization?.ToString(), body);
            Requests.Add(seen);
            return Respond(seen) ?? Route(seen);
        }

        private HttpResponseMessage Route(Seen seen)
        {
            var path = seen.Path[Prefix.Length..];
            var parts = path.Split('/');
            if (seen.Method != HttpMethod.Get.Method) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (parts is ["users", "@me"]) return Json(new { id = BotUser });
            if (parts is ["guilds", _]) return Json(Guild!);
            if (parts is ["guilds", _, "channels"]) return Json(Channels);
            if (parts is ["guilds", _, "threads", "active"]) return Json(new { threads = ActiveThreads });
            if (parts is ["channels", var parent, "threads", "archived", "public"])
                return Json(new { threads = ArchivedThreads.GetValueOrDefault(parent) ?? [], has_more = false });
            if (parts is ["channels", var channel, "messages"]) return Json(Page(channel, seen.Query));
            return Json(HttpStatusCode.NotFound, "{}");
        }

        private IEnumerable<object> Page(string channel, string query)
        {
            var all = Messages.GetValueOrDefault(channel) ?? [];
            var before = System.Web.HttpUtility.ParseQueryString(query)["before"];
            var start = before is null ? 0 : all.IndexOf(before) + 1;
            return all.Skip(start).Take(PageSize).Select(id => new { id, author = new { id = Authors.GetValueOrDefault(id, BotUser) } });
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    #endregion
}
