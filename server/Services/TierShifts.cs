using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// How a season's pool tiers moved against the season before it (by
/// <see cref="Seasons.NewestFirst"/>), each from its own pool rows. A mon missing
/// from a season's pool (banned or untiered there) has no tier in it.
/// </summary>
public static class TierShifts
{
    public sealed record SeasonRef(int Id, string Name);

    public sealed record Shift(string Name, string? Sprite, int DexNumber, string? From, string? To, string Change);

    /// <summary>A pool row's own shift, for the tier list: never Removed, whose mon is not in the pool.</summary>
    public sealed record PoolShift(string? From, string To, string Change);

    /// <summary>Previous is null for the earliest season, which has no shifts.</summary>
    public sealed record Result(SeasonRef Season, SeasonRef? Previous, IReadOnlyList<Shift> Shifts);

    public const string Up = "up";
    public const string Down = "down";
    public const string Added = "added";
    public const string Removed = "removed";

    private static readonly string[] GroupOrder = [Up, Down, Added, Removed];

    private sealed record Change(PokemonEntry Mon, Tier? From, Tier? To, string Kind);

    /// <summary>Null when the league is not a season.</summary>
    public static async Task<Result?> ForSeasonAsync(
        AppDbContext db,
        int leagueId,
        CancellationToken ct = default)
    {
        var seasons = await Seasons.NewestFirst(db).Select(l => new SeasonRef(l.Id, l.Name)).ToListAsync(ct);
        var index = seasons.FindIndex(s => s.Id == leagueId);
        if (index < 0)
            return null;
        var season = seasons[index];
        if (index + 1 == seasons.Count)
            return new Result(season, null, []);
        var previous = seasons[index + 1];

        var now = await PoolAsync(db, season.Id, ct);
        var before = await PoolAsync(db, previous.Id, ct);
        var changes = new List<Change>();
        foreach (var mon in now.Values)
        {
            if (!before.TryGetValue(mon.Name, out var was))
                changes.Add(new Change(mon, null, mon.Tier, Added));
            else if (was.Tier != mon.Tier)
                changes.Add(new Change(mon, was.Tier, mon.Tier, mon.Tier < was.Tier ? Up : Down));
        }
        changes.AddRange(before.Values
            .Where(was => !now.ContainsKey(was.Name))
            .Select(was => new Change(was, was.Tier, null, Removed)));

        var shifts = changes
            .OrderBy(c => Array.IndexOf(GroupOrder, c.Kind))
            .ThenBy(c => c.To ?? c.From)
            .ThenBy(c => c.From)
            .ThenBy(c => c.Mon.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new Shift(c.Mon.Name, c.Mon.Sprite, c.Mon.DexNumber, c.From?.ToString(), c.To?.ToString(), c.Kind))
            .ToList();
        return new Result(season, previous, shifts);
    }

    /// <summary>The shift of each mon in the season's pool, by name. Empty when the league is not a season.</summary>
    public static async Task<IReadOnlyDictionary<string, PoolShift>> ByPoolNameAsync(
        AppDbContext db,
        int leagueId,
        CancellationToken ct = default)
    {
        var result = await ForSeasonAsync(db, leagueId, ct);
        if (result is null)
            return new Dictionary<string, PoolShift>();
        return result.Shifts
            .Where(s => s.To is not null)
            .ToDictionary(s => s.Name, s => new PoolShift(s.From, s.To!, s.Change), StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<Dictionary<string, PokemonEntry>> PoolAsync(
        AppDbContext db,
        int leagueId,
        CancellationToken ct) =>
        await db.Pokemon.AsNoTracking()
            .Where(p => p.LeagueId == leagueId)
            .ToDictionaryAsync(p => p.Name, StringComparer.OrdinalIgnoreCase, ct);
}
