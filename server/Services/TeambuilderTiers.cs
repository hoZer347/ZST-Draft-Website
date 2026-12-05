using System.Text;
using DraftLeague.Web.Models;

namespace DraftLeague.Web.Services;

/// <summary>
/// Tells the Teambuilder's client server that the current season's tiers changed. It
/// owns <c>battle-server/data/tiers.json</c> and reads the tiers from
/// <c>GET /api/showdown/tiers</c>; the ping only makes it read them now rather than at its
/// next poll. <see cref="Request"/> coalesces bursts of changes into one ping. Failures are
/// logged, never thrown into a request.
/// </summary>
public sealed class TeambuilderTiers(
    IHttpClientFactory http,
    IConfiguration config,
    ILogger<TeambuilderTiers> log)
{
    public const string Client = nameof(TeambuilderTiers);
    private const string RefreshUrlKey = "Teambuilder:TiersRefreshUrl";
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(2);

    private readonly object m_gate = new();
    private bool m_requested;
    private bool m_looping;

    /// <summary>How long a request waits for further requests before the ping goes out.</summary>
    public TimeSpan Debounce { get; init; } = DefaultDebounce;

    private string? RefreshUrl => config[RefreshUrlKey] is { Length: > 0 } url ? url : null;

    /// <summary>Showdown's id rule: lowercase, letters and digits only.</summary>
    public static string ToId(string? value)
    {
        var id = new StringBuilder(value?.Length ?? 0);
        foreach (var c in value ?? "")
        {
            var lower = char.ToLowerInvariant(c);
            if (lower is (>= 'a' and <= 'z') or (>= '0' and <= '9')) id.Append(lower);
        }
        return id.ToString();
    }

    /// <summary>Species id to tier letter, untiered mons left out, sorted by id; the last row wins on a duplicate id.</summary>
    public static SortedDictionary<string, string> Build(IEnumerable<PokedexEntry> entries)
    {
        var tiers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e.Tier == PokedexTier.Untiered) continue;
            var id = ToId(string.IsNullOrWhiteSpace(e.Sprite) ? e.Name : e.Sprite);
            if (id.Length > 0) tiers[id] = e.Tier.ToString();
        }
        return tiers;
    }

    /// <summary>Asks for a ping soon; calls made while one is pending or running share the next one.</summary>
    public void Request()
    {
        if (RefreshUrl is null) return;
        lock (m_gate)
        {
            m_requested = true;
            if (m_looping) return;
            m_looping = true;
        }
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            await Task.Delay(Debounce);
            lock (m_gate)
            {
                if (!m_requested)
                {
                    m_looping = false;
                    return;
                }
                m_requested = false;
            }
            await PingAsync();
        }
    }

    private async Task PingAsync()
    {
        var url = RefreshUrl;
        if (url is null) return;
        try
        {
            using var res = await http.CreateClient(Client).PostAsync(url, null);
            if (!res.IsSuccessStatusCode)
                log.LogWarning("Teambuilder tiers: {Url} answered {Status}", url, (int)res.StatusCode);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Teambuilder tiers: could not reach {Url}", url);
        }
    }
}
