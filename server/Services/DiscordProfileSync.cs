using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Keeps each coach's cached Discord username and avatar hash current. They are
/// otherwise written only at sign-in, and sessions outlive that through rotating
/// refresh tokens, so a changed avatar left a dead CDN link. Asks Discord for each
/// real account with the bot token (Discord:BotToken) at start and then every
/// Discord:ProfileSyncMinutes.
/// </summary>
public sealed class DiscordProfileSync(
    IHttpClientFactory http, IServiceScopeFactory scopes, IConfiguration config,
    ILogger<DiscordProfileSync> log) : BackgroundService
{
    public const string Client = "DiscordProfileSync";
    private const string UserEndpoint = "https://discord.com/api/v10/users/";
    private const string UserAgent = "DiscordBot (https://github.com/hoZer347/ZST-Draft-Website, 1.0)";
    private const string BotScheme = "Bot";
    private const string RemainingHeader = "X-RateLimit-Remaining";
    private const string ResetAfterHeader = "X-RateLimit-Reset-After";
    private const int MaxSnowflakeDigits = 20;
    private const int DefaultSyncMinutes = 30;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RateLimitMargin = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FallbackRetryAfter = TimeSpan.FromSeconds(1);

    private bool loggedNoToken;

    public static bool IsSnowflake(string id)
        => id.Length is > 0 and <= MaxSnowflakeDigits
            && id.All(char.IsAsciiDigit)
            && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>Carries a coach's new username onto their teams in live seasons, which show it
    /// as the coach and team name. Imported seasons keep the name they were played under.</summary>
    public static Task RenameTeamsAsync(AppDbContext db, string discordId, string username, CancellationToken ct)
        => db.Teams
            .Where(t => t.CoachId == discordId
                && !t.League.Imported
                && (t.CoachName != username || t.Name != username))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.CoachName, username)
                .SetProperty(t => t.Name, username), ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = config.GetValue("Discord:ProfileSyncMinutes", DefaultSyncMinutes);
        var period = TimeSpan.FromMinutes(minutes > 0 ? minutes : DefaultSyncMinutes);
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            using var timer = new PeriodicTimer(period);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            var changed = await SyncAsync(ct);
            if (changed > 0) log.LogInformation("Discord profile sync updated {Count} user(s)", changed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Discord profile sync failed");
        }
    }

    /// <summary>Refreshes every Discord-backed user and returns how many rows changed.</summary>
    public async Task<int> SyncAsync(CancellationToken ct)
    {
        var token = config["Discord:BotToken"];
        if (string.IsNullOrWhiteSpace(token))
        {
            if (!loggedNoToken)
            {
                loggedNoToken = true;
                log.LogInformation("Discord:BotToken is not set, so coach profiles are not synced");
            }
            return 0;
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = (await db.Users.ToListAsync(ct)).Where(u => IsSnowflake(u.DiscordId)).ToList();
        if (users.Count == 0) return 0;

        var client = http.CreateClient(Client);
        var changed = 0;
        var renamed = new List<User>();
        foreach (var user in users)
        {
            var profile = await FetchAsync(client, token, user.DiscordId, ct);
            if (profile is null) continue;
            var (username, avatar) = profile.Value;
            var touched = false;
            if (!string.IsNullOrEmpty(username) && user.Username != username)
            {
                user.Username = username;
                renamed.Add(user);
                touched = true;
            }
            if (user.AvatarHash != avatar)
            {
                user.AvatarHash = avatar;
                touched = true;
            }
            if (touched) changed++;
        }

        if (changed == 0) return 0;
        await db.SaveChangesAsync(ct);
        foreach (var user in renamed)
            await RenameTeamsAsync(db, user.DiscordId, user.Username, ct);
        var notifier = scope.ServiceProvider.GetRequiredService<IDraftNotifier>();
        await notifier.PlayersChangedAsync(ct);
        return changed;
    }

    private async Task<(string? Username, string? Avatar)?> FetchAsync(
        HttpClient client, string token, string id, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, UserEndpoint + id);
                request.Headers.Authorization = new AuthenticationHeaderValue(BotScheme, token);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                using var response = await client.SendAsync(request, ct);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await Task.Delay(await RetryAfterAsync(response, ct) + RateLimitMargin, ct);
                    continue;
                }

                var exhausted = response.Headers.TryGetValues(RemainingHeader, out var remaining)
                    && remaining.FirstOrDefault() == "0";
                var resetAfter = ReadSeconds(response.Headers, ResetAfterHeader);

                if (!response.IsSuccessStatusCode)
                {
                    log.LogWarning("Discord profile lookup for {Id} returned {Status}", id, (int)response.StatusCode);
                    await WaitIfExhaustedAsync(exhausted, resetAfter, ct);
                    return null;
                }

                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                var root = doc.RootElement;
                var username = root.TryGetProperty("username", out var u) ? u.GetString() : null;
                var avatar = root.TryGetProperty("avatar", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString()
                    : null;
                await WaitIfExhaustedAsync(exhausted, resetAfter, ct);
                return (username, avatar);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException
                && !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Discord profile lookup for {Id} failed", id);
                return null;
            }
        }
        log.LogWarning("Discord profile lookup for {Id} stayed rate limited", id);
        return null;
    }

    private static async Task WaitIfExhaustedAsync(bool exhausted, TimeSpan? resetAfter, CancellationToken ct)
    {
        if (exhausted && resetAfter is { } wait) await Task.Delay(wait + RateLimitMargin, ct);
    }

    private static async Task<TimeSpan> RetryAfterAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("retry_after", out var el) && el.TryGetDouble(out var seconds))
                return TimeSpan.FromSeconds(seconds);
        }
        catch (JsonException)
        {
        }
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        return FallbackRetryAfter;
    }

    private static TimeSpan? ReadSeconds(HttpResponseHeaders headers, string name)
        => headers.TryGetValues(name, out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : null;
}
