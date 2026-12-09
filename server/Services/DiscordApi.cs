using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace DraftLeague.Web.Services;

/// <summary>What the bot's Discord callers share: the base URL, bot authentication,
/// snowflake checks and rate-limit handling.</summary>
public static class DiscordApi
{
    public const string ApiBaseKey = "Discord:ApiBase";
    public const string DefaultBaseUrl = "https://discord.com/api/v10/";
    public const string LiveProcessName = "DraftLeagueLive";
    public const string RemainingHeader = "X-RateLimit-Remaining";
    public const string ResetAfterHeader = "X-RateLimit-Reset-After";

    private const string UserAgent = "DiscordBot (https://github.com/hoZer347/ZST-Draft-Website, 1.0)";
    private const string BotScheme = "Bot";
    private const int MaxSnowflakeDigits = 20;
    private static readonly TimeSpan RateLimitMargin = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FallbackRetryAfter = TimeSpan.FromSeconds(1);

    public static string BaseUrl(IConfiguration config)
    {
        var configured = config[ApiBaseKey];
        if (string.IsNullOrWhiteSpace(configured)) return DefaultBaseUrl;
        return configured.EndsWith('/') ? configured : configured + "/";
    }

    /// <summary>Only the live process may reach real Discord; a test, demo or verify instance
    /// may only talk to a stub on this machine, so it can never message a real coach.</summary>
    public static bool MaySend(IConfiguration config, string? processPath)
        => new Uri(BaseUrl(config)).IsLoopback
            || string.Equals(Path.GetFileNameWithoutExtension(processPath), LiveProcessName, StringComparison.OrdinalIgnoreCase);

    public static bool MaySend(IConfiguration config) => MaySend(config, Environment.ProcessPath);

    public static bool IsSnowflake(string id)
        => id.Length is > 0 and <= MaxSnowflakeDigits
            && id.All(char.IsAsciiDigit)
            && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    public static void Authorise(HttpRequestMessage request, string token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue(BotScheme, token);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    public static async Task WaitIfExhaustedAsync(bool exhausted, TimeSpan? resetAfter, CancellationToken ct)
    {
        if (exhausted && resetAfter is { } wait) await Task.Delay(wait + RateLimitMargin, ct);
    }

    public static bool IsExhausted(HttpResponseHeaders headers)
        => headers.TryGetValues(RemainingHeader, out var remaining) && remaining.FirstOrDefault() == "0";

    public static TimeSpan Margin => RateLimitMargin;

    public static async Task<TimeSpan> RetryAfterAsync(HttpResponseMessage response, CancellationToken ct)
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

    public static TimeSpan? ReadSeconds(HttpResponseHeaders headers, string name)
        => headers.TryGetValues(name, out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : null;
}
