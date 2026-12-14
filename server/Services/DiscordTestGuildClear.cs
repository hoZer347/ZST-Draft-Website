using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

public sealed record DiscordGuildClearReport(string? Refused, int Channels, int Deleted, int Left);

/// <summary>The live league's pick channel, read from the server's user secrets: every run on this
/// machine shares them, and a test run's environment cannot override them.</summary>
public sealed record DiscordLiveLeague(string? PickChannelId)
{
    public const string PickChannelKey = DiscordNotifyOptions.Section + ":ChannelId";

    public static DiscordLiveLeague FromUserSecrets()
        => new(new ConfigurationBuilder()
            .AddUserSecrets(typeof(DiscordLiveLeague).Assembly, optional: true)
            .Build()[PickChannelKey]);
}

/// <summary>On a test run only, deletes the bot's own messages in every channel of the Discord test
/// guild once at startup. Fails closed: it needs positive proof of a staged test run against a guild
/// that is not the live league's, and any doubt means no request at all.</summary>
public sealed class DiscordTestGuildClear(
    IHttpClientFactory http,
    IConfiguration config,
    IHostEnvironment env,
    DiscordLiveLeague live,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<DiscordTestGuildClear> log) : BackgroundService
{
    public const string Client = "DiscordTestGuildClear";
    private const string GuildIdKey = "Discord:TestGuild:Id";
    private const string GuildNameKey = "Discord:TestGuild:Name";
    private const string BotTokenKey = "Discord:BotToken";
    private const string StagedSettingsFile = "demo-season.json";
    private const string StagedDiscordSection = "Discord";
    private const string StagedGuildIdKey = "GuildId";
    private const string StagedGuildNameKey = "GuildName";
    private const int TextChannel = 0;
    private const int VoiceChannel = 2;
    private const int AnnouncementChannel = 5;
    private const int StageChannel = 13;
    private const int ForumChannel = 15;
    private const int MediaChannel = 16;
    private const int PageSize = 100;
    private const int MaxTries = 5;
    private const int MinBulkCount = 2;
    private const long DiscordEpochMilliseconds = 1420070400000;
    private const int SnowflakeTimestampShift = 22;
    private static readonly TimeSpan BulkAgeLimit = TimeSpan.FromDays(14) - TimeSpan.FromHours(1);

    private static readonly HashSet<int> MessageTypes = [TextChannel, VoiceChannel, AnnouncementChannel, StageChannel];
    private static readonly HashSet<int> ThreadParentTypes = [TextChannel, AnnouncementChannel, ForumChannel, MediaChannel];

    private sealed record Reply(HttpStatusCode Status, JsonDocument? Body) : IDisposable
    {
        public bool Ok => (int)Status is >= 200 and < 300;

        public void Dispose() => Body?.Dispose();
    }

    private sealed class Counts
    {
        public int Deleted;
        public int Left;
    }

    #region Guards

    public static string? Refusal(
        IConfiguration config,
        IHostEnvironment env,
        string? processPath,
        DiscordLiveLeague live,
        string? databasePath)
    {
        var id = config[GuildIdKey];
        if (string.IsNullOrWhiteSpace(id) || !DiscordApi.IsSnowflake(id)) return "no valid test guild id configured";
        var name = config[GuildNameKey];
        if (string.IsNullOrWhiteSpace(name)) return "no test guild name configured";
        if (string.IsNullOrWhiteSpace(config[BotTokenKey])) return "no bot token";
        if (!env.IsDevelopment()) return "not a development run";
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), DiscordApi.LiveProcessName, StringComparison.OrdinalIgnoreCase))
            return "the live process never clears a guild";
        if (!Uri.TryCreate(DiscordApi.BaseUrl(config), UriKind.Absolute, out var baseUri) || !baseUri.IsLoopback)
            return "the Discord API base is not on this machine";
        if (live.PickChannelId is not { } liveChannel || !DiscordApi.IsSnowflake(liveChannel))
            return "the live league's pick channel is unknown, so the test guild cannot be told apart from it";
        if (config[DiscordLiveLeague.PickChannelKey] == liveChannel) return "this run posts to the live league's pick channel";
        if (!IsStagedFor(databasePath, id, name))
            return $"the database is not in a staged test root whose {StagedSettingsFile} names this test guild";
        return null;
    }

    private static bool IsStagedFor(string? databasePath, string guildId, string guildName)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) return false;
        var folder = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (folder is null) return false;
        var settings = Path.Combine(folder, StagedSettingsFile);
        if (!File.Exists(settings)) return false;
        try
        {
            using var staged = JsonDocument.Parse(File.ReadAllText(settings));
            return staged.RootElement.ValueKind == JsonValueKind.Object
                && staged.RootElement.TryGetProperty(StagedDiscordSection, out var discord)
                && ReadString(discord, StagedGuildIdKey) == guildId
                && ReadString(discord, StagedGuildNameKey) == guildName;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string? DatabasePath()
    {
        using var scope = scopes.CreateScope();
        var connection = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString();
        return connection is null ? null : new SqliteConnectionStringBuilder(connection).DataSource;
    }

    #endregion

    #region Clear

    public Task<DiscordGuildClearReport> ClearAsync(CancellationToken ct) => ClearAsync(Environment.ProcessPath, ct);

    public async Task<DiscordGuildClearReport> ClearAsync(string? processPath, CancellationToken ct)
    {
        var refusal = Refusal(config, env, processPath, live, DatabasePath());
        if (refusal is not null) return Refused(refusal);

        var guildId = config[GuildIdKey]!;
        var guildName = config[GuildNameKey]!;
        var token = config[BotTokenKey]!;
        var client = http.CreateClient(Client);
        var baseUrl = DiscordApi.BaseUrl(config);

        using var guild = await SendAsync(client, baseUrl, token, HttpMethod.Get, $"guilds/{guildId}", null, ct);
        if (!guild.Ok || guild.Body is null
            || ReadString(guild.Body.RootElement, "id") != guildId
            || ReadString(guild.Body.RootElement, "name") != guildName)
            return Refused($"guild {guildId} is not the test guild \"{guildName}\"");

        using var self = await SendAsync(client, baseUrl, token, HttpMethod.Get, "users/@me", null, ct);
        if (!self.Ok
            || self.Body is null
            || ReadString(self.Body.RootElement, "id") is not { } botId
            || !DiscordApi.IsSnowflake(botId))
            return Refused("could not tell which user the bot is");

        using var channelList = await SendAsync(client, baseUrl, token, HttpMethod.Get, $"guilds/{guildId}/channels", null, ct);
        if (!channelList.Ok || channelList.Body?.RootElement.ValueKind != JsonValueKind.Array)
            return Refused($"could not list channels of guild {guildId}");
        if (channelList.Body.RootElement.EnumerateArray().Any(c => ReadString(c, "id") == live.PickChannelId))
            return Refused($"guild {guildId} holds the live league's pick channel");

        var targets = new List<string>();
        var parents = new List<string>();
        foreach (var channel in channelList.Body.RootElement.EnumerateArray())
        {
            if (!InGuild(channel, guildId) || ReadString(channel, "id") is not { } channelId) continue;
            var type = ReadInt(channel, "type");
            if (MessageTypes.Contains(type)) targets.Add(channelId);
            if (ThreadParentTypes.Contains(type)) parents.Add(channelId);
        }

        using var active = await SendAsync(client, baseUrl, token, HttpMethod.Get, $"guilds/{guildId}/threads/active", null, ct);
        if (active.Ok && active.Body is not null && active.Body.RootElement.TryGetProperty("threads", out var activeThreads))
            AddThreads(activeThreads, guildId, targets);

        foreach (var parent in parents)
            await AddArchivedAsync(client, baseUrl, token, parent, guildId, targets, ct);

        var counts = new Counts();
        var scanned = 0;
        foreach (var target in targets.Distinct())
        {
            var ids = await ListMessagesAsync(client, baseUrl, token, target, botId, ct);
            if (ids is null) continue;
            scanned++;
            await DeleteAsync(client, baseUrl, token, target, ids, counts, ct);
        }

        log.LogInformation(
            "Test guild clear: {Channels} channels, {Deleted} messages deleted, {Left} left",
            scanned,
            counts.Deleted,
            counts.Left);
        return new DiscordGuildClearReport(null, scanned, counts.Deleted, counts.Left);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ClearAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            && !stoppingToken.IsCancellationRequested)
        {
            log.LogWarning(ex, "Test guild clear failed in transit");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private DiscordGuildClearReport Refused(string reason)
    {
        log.LogInformation("Test guild clear refused: {Reason}", reason);
        return new DiscordGuildClearReport(reason, 0, 0, 0);
    }

    #endregion

    #region Listing

    private static bool InGuild(JsonElement channel, string guildId)
        => ReadString(channel, "guild_id") == guildId;

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private static string? ReadAuthor(JsonElement message)
        => message.ValueKind == JsonValueKind.Object && message.TryGetProperty("author", out var author)
            ? ReadString(author, "id")
            : null;

    private static int ReadInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : -1;

    private static void AddThreads(JsonElement threads, string guildId, List<string> targets)
    {
        if (threads.ValueKind != JsonValueKind.Array) return;
        foreach (var thread in threads.EnumerateArray())
            if (InGuild(thread, guildId) && ReadString(thread, "id") is { } id)
                targets.Add(id);
    }

    private async Task AddArchivedAsync(
        HttpClient client,
        string baseUrl,
        string token,
        string parentId,
        string guildId,
        List<string> targets,
        CancellationToken ct)
    {
        string? before = null;
        while (true)
        {
            var query = before is null ? "" : "&before=" + Uri.EscapeDataString(before);
            using var page = await SendAsync(
                client, baseUrl, token, HttpMethod.Get, $"channels/{parentId}/threads/archived/public?limit={PageSize}{query}", null, ct);
            if (!page.Ok || page.Body is null) return;

            var root = page.Body.RootElement;
            if (!root.TryGetProperty("threads", out var threads) || threads.ValueKind != JsonValueKind.Array) return;
            AddThreads(threads, guildId, targets);

            var more = root.TryGetProperty("has_more", out var flag) && flag.ValueKind == JsonValueKind.True;
            var last = threads.GetArrayLength() > 0 ? threads[threads.GetArrayLength() - 1] : default;
            var next = last.ValueKind == JsonValueKind.Object
                && last.TryGetProperty("thread_metadata", out var meta)
                    ? ReadString(meta, "archive_timestamp")
                    : null;
            if (!more || next is null || next == before) return;
            before = next;
        }
    }

    private async Task<List<string>?> ListMessagesAsync(
        HttpClient client,
        string baseUrl,
        string token,
        string channelId,
        string botId,
        CancellationToken ct)
    {
        var ids = new List<string>();
        string? before = null;
        while (true)
        {
            var query = before is null ? "" : "&before=" + before;
            using var page = await SendAsync(
                client, baseUrl, token, HttpMethod.Get, $"channels/{channelId}/messages?limit={PageSize}{query}", null, ct);
            if (!page.Ok || page.Body?.RootElement.ValueKind != JsonValueKind.Array)
            {
                if (page.Status != HttpStatusCode.Forbidden)
                    log.LogWarning("Test guild clear could not list channel {Channel}: HTTP {Status}", channelId, (int)page.Status);
                return ids.Count > 0 ? ids : null;
            }

            var batch = page.Body!.RootElement.EnumerateArray()
                .Select(m => (Id: ReadString(m, "id"), Author: ReadAuthor(m)))
                .Where(m => m.Id is not null && DiscordApi.IsSnowflake(m.Id))
                .ToList();
            if (batch.Count == 0) return ids;

            ids.AddRange(batch.Where(m => m.Author == botId).Select(m => m.Id!));
            var oldest = batch.Select(m => m.Id!).MinBy(id => ulong.Parse(id, NumberStyles.None, CultureInfo.InvariantCulture))!;
            if (oldest == before) return ids;
            before = oldest;
        }
    }

    #endregion

    #region Deleting

    private async Task DeleteAsync(
        HttpClient client,
        string baseUrl,
        string token,
        string channelId,
        List<string> ids,
        Counts counts,
        CancellationToken ct)
    {
        var nowMilliseconds = time.GetUtcNow().ToUnixTimeMilliseconds();
        var cutoff = nowMilliseconds - (long)BulkAgeLimit.TotalMilliseconds;
        var young = ids.Where(id => SnowflakeMilliseconds(id) > cutoff).ToList();
        var old = ids.Where(id => SnowflakeMilliseconds(id) <= cutoff).ToList();
        var canBulk = true;

        foreach (var chunk in young.Chunk(PageSize))
        {
            if (canBulk && chunk.Length >= MinBulkCount)
            {
                using var bulk = await SendAsync(
                    client, baseUrl, token, HttpMethod.Post, $"channels/{channelId}/messages/bulk-delete", new { messages = chunk }, ct);
                if (bulk.Ok)
                {
                    counts.Deleted += chunk.Length;
                    continue;
                }
                if (bulk.Status == HttpStatusCode.Forbidden) canBulk = false;
                else
                {
                    counts.Left += chunk.Length;
                    continue;
                }
            }
            foreach (var id in chunk) await DeleteOneAsync(client, baseUrl, token, channelId, id, counts, ct);
        }

        foreach (var id in old) await DeleteOneAsync(client, baseUrl, token, channelId, id, counts, ct);
    }

    private static long SnowflakeMilliseconds(string id)
        => (long)(ulong.Parse(id, NumberStyles.None, CultureInfo.InvariantCulture) >> SnowflakeTimestampShift) + DiscordEpochMilliseconds;

    private async Task DeleteOneAsync(
        HttpClient client,
        string baseUrl,
        string token,
        string channelId,
        string messageId,
        Counts counts,
        CancellationToken ct)
    {
        using var reply = await SendAsync(client, baseUrl, token, HttpMethod.Delete, $"channels/{channelId}/messages/{messageId}", null, ct);
        if (reply.Ok || reply.Status == HttpStatusCode.NotFound) counts.Deleted++;
        else counts.Left++;
    }

    #endregion

    #region Transport

    private static async Task<Reply> SendAsync(
        HttpClient client,
        string baseUrl,
        string token,
        HttpMethod method,
        string path,
        object? body,
        CancellationToken ct)
    {
        var status = HttpStatusCode.TooManyRequests;
        for (var attempt = 0; attempt < MaxTries; attempt++)
        {
            using var request = new HttpRequestMessage(method, baseUrl + path);
            if (body is not null) request.Content = JsonContent.Create(body);
            DiscordApi.Authorise(request, token);
            using var response = await client.SendAsync(request, ct);
            status = response.StatusCode;

            if (status == HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(await DiscordApi.RetryAfterAsync(response, ct) + DiscordApi.Margin, ct);
                continue;
            }

            await DiscordApi.WaitIfExhaustedAsync(
                DiscordApi.IsExhausted(response.Headers),
                DiscordApi.ReadSeconds(response.Headers, DiscordApi.ResetAfterHeader),
                ct);
            return new Reply(status, await ParseAsync(response, ct));
        }
        return new Reply(status, null);
    }

    private static async Task<JsonDocument?> ParseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) return null;
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    #endregion
}
