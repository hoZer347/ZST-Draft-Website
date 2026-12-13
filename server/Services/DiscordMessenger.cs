using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace DraftLeague.Web.Services;

public enum DiscordSendOutcome
{
    Sent,
    Retry,
    Failed,
}

public sealed record DiscordSendResult(DiscordSendOutcome Outcome, string? Error = null, TimeSpan? RetryAfter = null);

public interface IDiscordMessenger
{
    Task<DiscordSendResult> SendAsync(
        string userId,
        string content,
        DiscordDelivery delivery,
        string? channelId,
        CancellationToken ct = default);

    Task<DiscordSendResult> AnnounceAsync(string? channelId, string content, CancellationToken ct = default);
}

/// <summary>Sends a coach a message as the bot: a DM, or a post in <c>channelId</c> that
/// pings them (<see cref="DiscordDelivery"/>).</summary>
public sealed class DiscordMessenger(
    IHttpClientFactory http,
    IConfiguration config,
    ILogger<DiscordMessenger> log) : IDiscordMessenger
{
    public const string Client = "DiscordMessenger";
    private const string BotTokenKey = "Discord:BotToken";
    private const string NotLive = "only the live server may message real Discord";
    private const int DmsClosedCode = 50007;
    private const int ServerErrorFloor = 500;

    public async Task<DiscordSendResult> SendAsync(
        string userId,
        string content,
        DiscordDelivery delivery,
        string? channelId,
        CancellationToken ct = default)
    {
        var token = config[BotTokenKey];
        if (string.IsNullOrWhiteSpace(token)) return Failure("no bot token");
        if (!DiscordApi.MaySend(config)) return Failure(NotLive);

        var client = http.CreateClient(Client);
        var baseUrl = DiscordApi.BaseUrl(config);

        try
        {
            return delivery == DiscordDelivery.Dm
                ? await SendDmAsync(client, baseUrl, token, userId, content, ct)
                : await SendToChannelAsync(client, baseUrl, token, channelId, userId, content, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Discord send to {User} failed in transit", userId);
            return new DiscordSendResult(DiscordSendOutcome.Retry, ex.Message);
        }
    }

    public async Task<DiscordSendResult> AnnounceAsync(string? channelId, string content, CancellationToken ct = default)
    {
        var token = config[BotTokenKey];
        if (string.IsNullOrWhiteSpace(token)) return Failure("no bot token");
        if (!DiscordApi.MaySend(config)) return Failure(NotLive);
        if (string.IsNullOrWhiteSpace(channelId)) return Failure("no channel id");

        try
        {
            var body = new { content, allowed_mentions = new { parse = Array.Empty<string>() } };
            return await PostAsync(http.CreateClient(Client), DiscordApi.BaseUrl(config), token, channelId, body, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Discord announcement to channel {Channel} failed in transit", channelId);
            return new DiscordSendResult(DiscordSendOutcome.Retry, ex.Message);
        }
    }

    private static DiscordSendResult Failure(string error) => new(DiscordSendOutcome.Failed, error);

    private static async Task<DiscordSendResult> SendDmAsync(
        HttpClient client,
        string baseUrl,
        string token,
        string userId,
        string content,
        CancellationToken ct)
    {
        using var open = Request(HttpMethod.Post, baseUrl + "users/@me/channels", token, new { recipient_id = userId });
        using var opened = await client.SendAsync(open, ct);
        if (!opened.IsSuccessStatusCode) return await ClassifyAsync(opened, ct);

        using var doc = await JsonDocument.ParseAsync(await opened.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var channel = doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        if (string.IsNullOrEmpty(channel)) return Failure("no DM channel id returned");
        return await PostAsync(client, baseUrl, token, channel, MentionBody(userId, content), ct);
    }

    private static Task<DiscordSendResult> SendToChannelAsync(
        HttpClient client,
        string baseUrl,
        string token,
        string? channelId,
        string userId,
        string content,
        CancellationToken ct)
        => string.IsNullOrWhiteSpace(channelId)
            ? Task.FromResult(Failure("no channel id"))
            : PostAsync(client, baseUrl, token, channelId, MentionBody(userId, $"<@{userId}>, {content}"), ct);

    private static object MentionBody(string userId, string content)
        => new { content, allowed_mentions = new { users = new[] { userId } } };

    private static async Task<DiscordSendResult> PostAsync(
        HttpClient client,
        string baseUrl,
        string token,
        string channelId,
        object body,
        CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, $"{baseUrl}channels/{channelId}/messages", token, body);
        using var response = await client.SendAsync(request, ct);
        return response.IsSuccessStatusCode
            ? new DiscordSendResult(DiscordSendOutcome.Sent)
            : await ClassifyAsync(response, ct);
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string token, object body)
    {
        var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        DiscordApi.Authorise(request, token);
        return request;
    }

    private static async Task<DiscordSendResult> ClassifyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return new DiscordSendResult(
                DiscordSendOutcome.Retry,
                "rate limited",
                await DiscordApi.RetryAfterAsync(response, ct));

        var error = await ReadErrorAsync(response, ct);
        return (int)response.StatusCode >= ServerErrorFloor
            ? new DiscordSendResult(DiscordSendOutcome.Retry, error)
            : Failure(error);
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var number) ? number : 0;
            if (code == DmsClosedCode) return "DMs closed";
            var message = root.TryGetProperty("message", out var m) ? m.GetString() : null;
            return code != 0 ? $"HTTP {status}, Discord error {code}: {message}" : $"HTTP {status}: {message}";
        }
        catch (JsonException)
        {
            return $"HTTP {status}";
        }
    }
}
