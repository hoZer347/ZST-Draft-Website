using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DraftLeague.Web.Tests;

/// <summary>
/// A real draft on a server misconfigured as a test run against the live league's guild (test guild
/// id and name, a loopback API base, Development, notifications on): starting it, picking and
/// resuming it after a restart send Discord no delete of any kind.
/// </summary>
public sealed class DiscordTestGuildClearDraftTests : DraftScenarioBase
{
    private const string ApiBase = "http://127.0.0.1:9/api/v10/";
    private const string Prefix = "/api/v10/";
    private const string BotUser = "800000000000000001";
    private const string LiveGuild = "500000000000000002";
    private const string LiveGuildName = "The Real League";
    private const string LiveChannel = "600000000000000009";
    private const string PostedId = "900000000000000001";
    private const string BulkDelete = "/bulk-delete";
    private const long DiscordEpochMilliseconds = 1420070400000;
    private const int SnowflakeShift = 22;
    private const int TextType = 0;

    private readonly ConcurrentQueue<(string Method, string Path)> m_requests = new();

    [Fact]
    public async Task ARealDraftsStartPickAndResumeDeleteNothing()
    {
        var first = new LiveGuildFactory(m_requests);
        try
        {
            await ClearFinishedAsync(first);
            await AssertRecordedAsync(first);
            var (admin, draftId, byTeam) = await StartAsync(first, "coach-a", "coach-b");
            await PickOnceAsync(admin, draftId, byTeam);
            await first.DisposeAsync();

            var resumed = new LiveGuildFactory(m_requests) { DbPath = first.DbPath };
            try
            {
                await ClearFinishedAsync(resumed);
                var resumedAdmin = await resumed.SignedInAsAsync("admin", admin: true);
                var resumedTeams = await TeamsAsync(resumed, draftId, "coach-a", "coach-b");
                Assert.Equal("Running", (await StateAsync(resumedAdmin, draftId)).GetProperty("state").GetString());
                await PickOnceAsync(resumedAdmin, draftId, resumedTeams);
            }
            finally
            {
                await ((IAsyncLifetime)resumed).DisposeAsync();
            }
        }
        finally
        {
            await ((IAsyncLifetime)first).DisposeAsync();
        }

        Assert.DoesNotContain(m_requests, r => r.Method == HttpMethod.Delete.Method);
        Assert.DoesNotContain(m_requests, r => r.Path.EndsWith(BulkDelete));
    }

    private async Task AssertRecordedAsync(LiveGuildFactory factory)
    {
        var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(DiscordTestGuildClear.Client);
        using var _ = await client.GetAsync(ApiBase + "users/@me");
        Assert.Contains(m_requests, r => r.Path == $"{Prefix}users/@me");
    }

    private static async Task ClearFinishedAsync(LiveGuildFactory factory)
        => await factory.Services.GetServices<IHostedService>().OfType<DiscordTestGuildClear>().Single().ExecuteTask!;

    private async Task<(HttpClient Admin, int DraftId, Dictionary<int, HttpClient> ByTeam)> StartAsync(
        LiveGuildFactory factory,
        params string[] coaches)
    {
        var admin = await factory.SignedInAsAsync("admin", admin: true);
        var draftId = await DraftIdAsync(admin);
        foreach (var coach in coaches)
        {
            var client = await factory.SignedInAsAsync(coach);
            (await client.PostAsync($"/api/drafts/{draftId}/ready", null)).EnsureSuccessStatusCode();
        }
        (await admin.PostAsync($"/api/admin/drafts/{draftId}/start", null)).EnsureSuccessStatusCode();
        return (admin, draftId, await TeamsAsync(factory, draftId, coaches));
    }

    private static async Task<Dictionary<int, HttpClient>> TeamsAsync(
        LiveGuildFactory factory,
        int draftId,
        params string[] coaches)
    {
        var byTeam = new Dictionary<int, HttpClient>();
        foreach (var coach in coaches)
        {
            var client = await factory.SignedInAsAsync(coach);
            byTeam[Int(await StateAsync(client, draftId), "myTeamId")] = client;
        }
        return byTeam;
    }

    private static string Snowflake(DateTimeOffset at, int sequence)
        => (((ulong)(at.ToUnixTimeMilliseconds() - DiscordEpochMilliseconds) << SnowflakeShift) | (ulong)sequence).ToString();

    private sealed class LiveGuildFactory(ConcurrentQueue<(string Method, string Path)> requests) : DraftLeagueFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration(cfg =>
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Discord:BotToken"] = "live-bot-token",
                    ["Discord:ApiBase"] = ApiBase,
                    ["Discord:TestGuild:Id"] = LiveGuild,
                    ["Discord:TestGuild:Name"] = LiveGuildName,
                    ["Discord:Notify:Enabled"] = "true",
                    ["Discord:Notify:ChannelId"] = LiveChannel,
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(new DiscordLiveLeague(LiveChannel));
                services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new LiveDiscord(requests)));
            });
        }
    }

    private sealed class LiveDiscord(ConcurrentQueue<(string Method, string Path)> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            requests.Enqueue((request.Method.Method, uri.AbsolutePath));
            return Task.FromResult(Route(request.Method, uri));
        }

        private static HttpResponseMessage Route(HttpMethod method, Uri uri)
        {
            if (!uri.AbsolutePath.StartsWith(Prefix)) return Json(HttpStatusCode.NotFound, new { });
            if (method != HttpMethod.Get) return Json(HttpStatusCode.OK, new { id = PostedId, channel_id = LiveChannel });
            var parts = uri.AbsolutePath[Prefix.Length..].Split('/');
            var now = DateTimeOffset.UtcNow;
            return parts switch
            {
                ["users", "@me"] => Json(HttpStatusCode.OK, new { id = BotUser }),
                ["guilds", _] => Json(HttpStatusCode.OK, new { id = LiveGuild, name = LiveGuildName }),
                ["guilds", _, "channels"] => Json(HttpStatusCode.OK, new[] { new { id = LiveChannel, type = TextType, guild_id = LiveGuild } }),
                ["guilds", _, "threads", "active"] => Json(HttpStatusCode.OK, new { threads = Array.Empty<object>() }),
                ["channels", _, "threads", "archived", "public"] => Json(HttpStatusCode.OK, new { threads = Array.Empty<object>(), has_more = false }),
                ["channels", _, "messages"] when uri.Query.Contains("before=") => Json(HttpStatusCode.OK, Array.Empty<object>()),
                ["channels", _, "messages"] => Json(HttpStatusCode.OK, new[]
                {
                    new { id = Snowflake(now.AddMinutes(-2), 1), author = new { id = BotUser } },
                    new { id = Snowflake(now.AddMinutes(-1), 2), author = new { id = BotUser } },
                    new { id = Snowflake(now.AddDays(-20), 3), author = new { id = BotUser } },
                }),
                _ => Json(HttpStatusCode.NotFound, new { }),
            };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
