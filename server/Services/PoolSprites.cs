using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// A mon's sprite slug is a fact about the mon, not the season: past seasons keep the slug
/// they were drafted or imported with, so a slug the sheet has since corrected (Rotom-Fan once
/// pointed at plain Rotom) would stay wrong there forever. The newest season with a pokédex
/// holds the sheet's current slugs; every other season's pool and pokédex rows take them by name.
/// </summary>
public static class PoolSprites
{
    /// <returns>How many rows changed.</returns>
    public static async Task<int> AlignAsync(AppDbContext db, CancellationToken ct = default)
    {
        var sourceId = await Seasons.IdsNewestFirst(db)
            .Where(id => db.Pokedex.Any(e => e.LeagueId == id))
            .Select(id => (int?)id)
            .FirstOrDefaultAsync(ct);
        if (sourceId is null) return 0;

        var slugs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in await db.Pokedex.AsNoTracking()
            .Where(e => e.LeagueId == sourceId && e.Sprite != null && e.Sprite != "")
            .Select(e => new { e.Name, e.Sprite })
            .ToListAsync(ct))
            slugs.TryAdd(e.Name, e.Sprite!);

        var changed = 0;
        foreach (var row in await db.Pokemon.Where(p => p.LeagueId != sourceId).ToListAsync(ct))
            changed += Align(row, slugs);
        foreach (var row in await db.Pokedex.Where(e => e.LeagueId != sourceId).ToListAsync(ct))
            changed += Align(row, slugs);
        if (changed > 0) await db.SaveChangesAsync(ct);
        return changed;
    }

    private static int Align(
        PokemonProfile row,
        IReadOnlyDictionary<string, string> slugs)
    {
        if (!slugs.TryGetValue(row.Name, out var slug) || slug == row.Sprite) return 0;
        row.Sprite = slug;
        return 1;
    }
}
