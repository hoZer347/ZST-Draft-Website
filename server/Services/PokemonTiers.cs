using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// A Pokemon's tier changes between seasons, so a view that spans seasons shows its
/// most recent tier: the one in the newest season's pool that lists it.
/// </summary>
public static class PokemonTiers
{
    /// <summary>Name (case-insensitive) to the tier in the newest season's pool that lists it, across every league.</summary>
    public static async Task<Dictionary<string, Tier>> MostRecentAsync(AppDbContext db, CancellationToken ct = default)
    {
        var newestFirst = await Seasons.IdsNewestFirst(db).ToListAsync(ct);
        var rank = newestFirst
            .Select((id, i) => (id, i))
            .ToDictionary(x => x.id, x => x.i);
        var pool = await db.Pokemon
            .Select(p => new { p.LeagueId, p.Name, p.Tier })
            .ToListAsync(ct);

        var best = new Dictionary<string, (int Rank, Tier Tier)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in pool)
        {
            if (string.IsNullOrEmpty(p.Name)) continue;
            var r = rank.GetValueOrDefault(p.LeagueId, int.MaxValue);
            if (!best.TryGetValue(p.Name, out var seen) || r < seen.Rank)
                best[p.Name] = (r, p.Tier);
        }
        return best.ToDictionary(kv => kv.Key, kv => kv.Value.Tier, StringComparer.OrdinalIgnoreCase);
    }
}
