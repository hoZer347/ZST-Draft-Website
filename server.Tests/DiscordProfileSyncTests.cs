using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// A coach's Discord avatar and username are refreshed from Discord without them signing in
/// again, so a changed avatar never leaves the site pointing at a dead CDN hash.
/// </summary>
public class DiscordProfileSyncTests(DraftLeagueFactory factory) : IClassFixture<DraftLeagueFactory>
{
    private const string BotToken = "test-bot-token";
    private const string UsersPath = "/api/v10/users/";
    private const string CdnAvatars = "https://cdn.discordapp.com/avatars/";
    private const string DefaultAvatars = "https://cdn.discordapp.com/embed/avatars/";
    private const int SnowflakeTimestampShift = 22;
    private const int DefaultAvatarCount = 6;

    private sealed record Profile(string Username, string? Avatar);

    private sealed class StubDiscord : HttpMessageHandler
    {
        public readonly ConcurrentDictionary<string, Profile> Profiles = new();
        public readonly ConcurrentDictionary<string, int> Asked = new();
        public readonly ConcurrentQueue<string?> Auth = new();
        public int RateLimitFirst;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (!path.StartsWith(UsersPath))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var id = path[UsersPath.Length..];
            Auth.Enqueue(req.Headers.Authorization?.ToString());
            Asked.AddOrUpdate(id, 1, (_, n) => n + 1);

            if (Interlocked.Exchange(ref RateLimitFirst, 0) == 1)
                return Task.FromResult(Json(HttpStatusCode.TooManyRequests, new { message = "You are being rate limited.", retry_after = 0.01, global = false }));

            return Task.FromResult(Profiles.TryGetValue(id, out var p)
                ? Json(HttpStatusCode.OK, new { id, username = p.Username, avatar = p.Avatar, global_name = p.Username })
                : Json(HttpStatusCode.NotFound, new { message = "Unknown User", code = 10013 }));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
    }

    private WebApplicationFactory<Program> With(StubDiscord discord) =>
        factory.WithWebHostBuilder(b =>
        {
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Discord:BotToken"] = BotToken,
            }));
            b.ConfigureTestServices(s =>
                s.AddHttpClient(DiscordProfileSync.Client).ConfigurePrimaryHttpMessageHandler(() => discord));
        });

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> app, string id, string name, string? avatar)
    {
        var client = app.CreateClient();
        var query = $"name={name}" + (avatar is null ? "" : $"&avatar={avatar}");
        var res = await client.PostAsync($"/dev/token/{id}?{query}", null);
        res.EnsureSuccessStatusCode();
        var token = await res.Content.ReadFromJsonAsync<DraftLeagueFactory.DevToken>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token!.AccessToken);
        return client;
    }

    private static async Task<JsonElement> PlayerAsync(HttpClient client, string id)
    {
        var players = await client.GetFromJsonAsync<JsonElement>("/api/players/");
        return players.EnumerateArray().Single(p => p.GetProperty("discordId").GetString() == id);
    }

    private static Task<int> SyncAsync(WebApplicationFactory<Program> app) =>
        app.Services.GetRequiredService<DiscordProfileSync>().SyncAsync(CancellationToken.None);

    [Fact]
    public async Task A_changed_discord_avatar_and_name_reach_the_site_without_a_new_sign_in()
    {
        const string id = "411017562558824459";
        var discord = new StubDiscord();
        await using var app = With(discord);
        var client = await SignInAsync(app, id, "oldname", "oldhash");

        discord.Profiles[id] = new Profile("newname", "newhash");
        Assert.True(await SyncAsync(app) >= 1);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal($"{CdnAvatars}{id}/newhash.png", me.GetProperty("avatarUrl").GetString());
        Assert.Equal("newname", me.GetProperty("username").GetString());

        var player = await PlayerAsync(client, id);
        Assert.Equal($"{CdnAvatars}{id}/newhash.png", player.GetProperty("avatarUrl").GetString());
        Assert.Equal("newname", player.GetProperty("username").GetString());
        Assert.All(discord.Auth, a => Assert.Equal($"Bot {BotToken}", a));
    }

    [Fact]
    public async Task A_removed_avatar_falls_back_to_the_discord_default()
    {
        const string id = "759825094922338354";
        var discord = new StubDiscord();
        await using var app = With(discord);
        var client = await SignInAsync(app, id, "raccoon", "oldhash");

        discord.Profiles[id] = new Profile("raccoon", null);
        await SyncAsync(app);

        var expected = $"{DefaultAvatars}{(ulong.Parse(id) >> SnowflakeTimestampShift) % DefaultAvatarCount}.png";
        Assert.Equal(expected, (await PlayerAsync(client, id)).GetProperty("avatarUrl").GetString());
    }

    [Fact]
    public async Task Synthetic_accounts_are_never_looked_up_and_unknown_users_are_left_alone()
    {
        const string gone = "1091665815637610536";
        var discord = new StubDiscord();
        await using var app = With(discord);
        await SignInAsync(app, "coach-sync", "Dummy", null);
        var client = await SignInAsync(app, gone, "ginger", "keephash");

        await SyncAsync(app);

        Assert.False(discord.Asked.ContainsKey("coach-sync"));
        Assert.False(discord.Asked.ContainsKey("admin"));
        Assert.True(discord.Asked.ContainsKey(gone));
        var player = await PlayerAsync(client, gone);
        Assert.Equal($"{CdnAvatars}{gone}/keephash.png", player.GetProperty("avatarUrl").GetString());
        Assert.Equal("ginger", player.GetProperty("username").GetString());
    }

    [Fact]
    public async Task A_rate_limited_lookup_waits_and_retries()
    {
        const string id = "571451623826522114";
        var discord = new StubDiscord();
        await using var app = With(discord);
        var client = await SignInAsync(app, id, "whale", "oldhash");

        discord.Profiles.Clear();
        discord.Profiles[id] = new Profile("whale", "freshhash");
        discord.Asked.Clear();
        discord.RateLimitFirst = 1;
        await SyncAsync(app);

        Assert.Equal($"{CdnAvatars}{id}/freshhash.png", (await PlayerAsync(client, id)).GetProperty("avatarUrl").GetString());
    }

    [Fact]
    public async Task A_renamed_coach_is_renamed_on_live_season_teams_but_not_imported_ones()
    {
        const string id = "759825094922338355";
        const string oldName = "king__raccoon";
        const string newName = "ikea__shork";
        var discord = new StubDiscord();
        await using var app = With(discord);
        await SignInAsync(app, id, oldName, "hash");

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var liveLeague = new League { Name = "Rename live", OwnerId = "owner" };
        var pastLeague = new League { Name = "Rename past", OwnerId = "owner", Imported = true };
        db.Leagues.AddRange(liveLeague, pastLeague);
        await db.SaveChangesAsync();
        try
        {
            var liveTeam = new Team { LeagueId = liveLeague.Id, Name = oldName, CoachId = id, CoachName = oldName };
            var pastTeam = new Team { LeagueId = pastLeague.Id, Name = oldName, CoachId = id, CoachName = oldName };
            db.Teams.AddRange(liveTeam, pastTeam);
            await db.SaveChangesAsync();

            discord.Profiles[id] = new Profile(newName, "hash");
            await SyncAsync(app);

            var teams = await db.Teams.AsNoTracking()
                .Where(t => t.Id == liveTeam.Id || t.Id == pastTeam.Id)
                .ToDictionaryAsync(t => t.Id);
            Assert.Equal(newName, teams[liveTeam.Id].CoachName);
            Assert.Equal(newName, teams[liveTeam.Id].Name);
            Assert.Equal(oldName, teams[pastTeam.Id].CoachName);
            Assert.Equal(oldName, teams[pastTeam.Id].Name);
        }
        finally
        {
            await db.Leagues.Where(l => l.Id == liveLeague.Id || l.Id == pastLeague.Id).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Without_a_bot_token_the_sync_never_calls_discord()
    {
        const string id = "131083542439395328";
        var discord = new StubDiscord();
        await using var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddHttpClient(DiscordProfileSync.Client).ConfigurePrimaryHttpMessageHandler(() => discord)));
        await SignInAsync(app, id, "mathgeek", "oldhash");
        discord.Profiles[id] = new Profile("mathgeek", "newhash");

        Assert.Equal(0, await SyncAsync(app));
        Assert.Empty(discord.Asked);
    }
}
