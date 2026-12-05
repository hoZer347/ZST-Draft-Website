using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Hubs;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

public sealed record PokedexTierRequest(string? Tier);

/// <summary>
/// The admin tier editor (one season's pokédex, and edits to one mon's tier) and the
/// Teambuilder's read of the current season's tiers. The editor's season is the
/// <c>season</c> query (omitted means the current season); imported seasons list but never edit.
/// </summary>
public static class PokedexApi
{
    private const string WrongSeasonError = "That mon belongs to a different season";
    private const string DraftedError = "Drafted this season";

    public static void MapPokedexApi(this WebApplication app, string? corsPolicy = null)
    {
        app.MapGet("/api/showdown/tiers", async (AppDbContext db, CancellationToken ct) =>
        {
            var leagueId = await Seasons.CurrentIdAsync(db, ct);
            var entries = await db.Pokedex.AsNoTracking().Where(p => p.LeagueId == leagueId).ToListAsync(ct);
            return Results.Ok(TeambuilderTiers.Build(entries));
        });

        var admin = app.MapGroup("/api/admin").RequireAuthorization(p => p.RequireRole("admin"));
        if (corsPolicy is not null) admin.RequireCors(corsPolicy);

        admin.MapGet("/pokedex", async (
            ClaimsPrincipal me,
            AppDbContext db,
            PokedexSync sync,
            string? season,
            CancellationToken ct) =>
        {
            if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
            var leagueId = await Seasons.LeagueIdAsync(db, season, ct);
            if (leagueId is null)
                return string.IsNullOrEmpty(season) ? Results.Ok(Array.Empty<object>()) : Results.NotFound();

            if (!await db.Pokedex.AnyAsync(p => p.LeagueId == leagueId, ct))
            {
                if (leagueId == await Seasons.CurrentIdAsync(db, ct)) await sync.RefreshAsync(leagueId.Value, ct);
                else await sync.SeedFromPoolAsync(leagueId.Value, ct);
            }

            var entries = await db.Pokedex.AsNoTracking().Where(p => p.LeagueId == leagueId).ToListAsync(ct);
            var held = await HeldNamesAsync(db, leagueId.Value, ct);
            var frozen = await Seasons.IsImportedAsync(db, leagueId.Value, ct);
            return Results.Ok(entries
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => ToRow(p, held.Contains(p.Name), frozen))
                .ToList());
        });

        admin.MapPut("/pokedex/{id:int}", async (
            int id,
            PokedexTierRequest req,
            ClaimsPrincipal me,
            AppDbContext db,
            PokedexSync sync,
            IHubContext<DraftHub> hub,
            string? season,
            CancellationToken ct) =>
        {
            if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();

            var named = Enum.GetNames<PokedexTier>()
                .FirstOrDefault(n => n.Equals(req.Tier?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (named is null) return Results.BadRequest(new { error = "Unknown tier" });
            var tier = Enum.Parse<PokedexTier>(named);

            var entry = await db.Pokedex.FirstOrDefaultAsync(p => p.Id == id, ct);
            if (entry is null) return Results.NotFound();
            var leagueId = await Seasons.LeagueIdAsync(db, season, ct);
            if (leagueId is null) return Results.NotFound();
            if (entry.LeagueId != leagueId)
                return Results.Conflict(new { error = WrongSeasonError });
            if (await Seasons.IsImportedAsync(db, entry.LeagueId, ct))
                return Results.Conflict(new { error = Seasons.ImportedError });

            var held = await HeldNamesAsync(db, entry.LeagueId, ct);
            var isHeld = held.Contains(entry.Name);
            if (isHeld && tier.ToPoolTier() is null)
                return Results.Conflict(new { error = DraftedError });

            entry.Tier = tier;
            await db.SaveChangesAsync(ct);
            await sync.MaterialisePoolAsync(entry.LeagueId, [entry.Name], ct);
            await sync.RequestTeambuilderRefreshAsync(entry.LeagueId, ct);
            await hub.Clients.All.SendAsync("poolChanged", new { leagueId = entry.LeagueId }, ct);
            return Results.Ok(ToRow(entry, isHeld, false));
        });
    }

    private static async Task<HashSet<string>> HeldNamesAsync(AppDbContext db, int leagueId, CancellationToken ct) =>
        (await PokedexSync.ProtectedPool(db, leagueId).Select(p => p.Name).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

    private static object ToRow(PokedexEntry p, bool drafted, bool frozen) => new
    {
        id = p.Id,
        name = p.Name,
        tier = p.Tier.ToString(),
        sprite = p.Sprite,
        dex = p.DexNumber,
        drafted,
        frozen,
    };
}
