using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Each season is its own league. The newest league is the current season the
/// site runs; older leagues stay as history, still readable (e.g. by the Stats
/// season filter).
/// </summary>
public static class Seasons
{
    public sealed record Season(int Id, string Name, bool Current);

    public sealed record CreateResult(Season? Season, string? Error);

    /// <summary>The current season's league id, or null when there is no league.</summary>
    public static Task<int?> CurrentIdAsync(AppDbContext db, CancellationToken ct = default) =>
        db.Leagues.OrderByDescending(l => l.Id).Select(l => (int?)l.Id).FirstOrDefaultAsync(ct);

    /// <summary>The current season's teams.</summary>
    public static IQueryable<Team> CurrentTeams(AppDbContext db) =>
        db.Teams.Where(t => t.LeagueId == db.Leagues.Max(l => l.Id));

    /// <summary>The current season's draft, or null when there is none.</summary>
    public static Task<Draft?> CurrentDraftAsync(AppDbContext db, CancellationToken ct = default) =>
        db.Drafts.Where(d => d.LeagueId == db.Leagues.Max(l => l.Id)).FirstOrDefaultAsync(ct);

    /// <summary>Every season, current first, then older ones newest first.</summary>
    public static async Task<List<Season>> ListAsync(AppDbContext db, CancellationToken ct = default)
    {
        var leagues = await db.Leagues.OrderByDescending(l => l.Id).Select(l => new { l.Id, l.Name }).ToListAsync(ct);
        return leagues.Select((l, i) => new Season(l.Id, l.Name, i == 0)).ToList();
    }

    /// <summary>
    /// Starts the next season: a new league carrying the current one's rules,
    /// settings and pool (none of it drafted), with a fresh not-started draft.
    /// Refused while the current season's draft is still under way.
    /// </summary>
    public static async Task<CreateResult> CreateNextAsync(
        AppDbContext db,
        string? name,
        CancellationToken ct = default)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new(null, "Name the new season.");
        if (await db.Leagues.AnyAsync(l => l.Name == trimmed, ct))
            return new(null, $"A season named \"{trimmed}\" already exists.");

        var currentId = await CurrentIdAsync(db, ct);
        if (currentId is null)
            return new(null, "There is no season to follow.");
        var current = await db.Leagues
            .Include(l => l.TierRules)
            .Include(l => l.Pool)
            .Include(l => l.Draft)
            .AsSplitQuery()
            .FirstAsync(l => l.Id == currentId, ct);
        if (current.Draft is { State: DraftState.Running or DraftState.Paused })
            return new(null, "Finish the current draft first.");

        var next = new League
        {
            Name = trimmed,
            Description = current.Description,
            OwnerId = current.OwnerId,
            PickTimerSeconds = current.PickTimerSeconds,
            SeasonWeeks = current.SeasonWeeks,
            TierRules = current.TierRules
                .Select(r => new TierRule { Tier = r.Tier, SlotsPerTeam = r.SlotsPerTeam, OptionsOffered = r.OptionsOffered })
                .ToList(),
            Pool = current.Pool.Select(CopyUndrafted).ToList(),
            Draft = new Draft(),
        };
        db.Leagues.Add(next);
        await db.SaveChangesAsync(ct);
        return new(new Season(next.Id, next.Name, true), null);
    }

    private static PokemonEntry CopyUndrafted(PokemonEntry p) => new()
    {
        Name = p.Name,
        Tier = p.Tier,
        DexNumber = p.DexNumber,
        Sprite = p.Sprite,
        Hp = p.Hp,
        Atk = p.Atk,
        Def = p.Def,
        SpAtk = p.SpAtk,
        SpDef = p.SpDef,
        Speed = p.Speed,
        Type1 = p.Type1,
        Type2 = p.Type2,
        Ability1 = p.Ability1,
        Ability2 = p.Ability2,
        HiddenAbility = p.HiddenAbility,
    };
}
