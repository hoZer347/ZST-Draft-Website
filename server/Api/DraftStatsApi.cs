using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Services;

namespace DraftLeague.Web.Api;

/// <summary>
/// Analytics over a league's draft (see <see cref="DraftStats"/>). The routes only
/// translate the season choice into league ids.
/// </summary>
public static class DraftStatsApi
{
    public static void MapDraftStatsApi(this WebApplication app, string? corsPolicy = null)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        if (corsPolicy is not null) api.RequireCors(corsPolicy);

        api.MapGet("/leagues/{leagueId:int}/draft-stats", async (int leagueId, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
        {
            if (!await DraftStats.HasDraftAsync(db, leagueId, ct)) return Results.NotFound();
            return Results.Ok(await DraftStats.ComputeAsync(db, [leagueId], me.DiscordId(), ct));
        });

        // `season` is a league id or "all"; omitted, the current season.
        api.MapGet("/draft-stats", async (string? season, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
        {
            var leagueIds = await SeasonStats.LeagueIdsAsync(db, season, ct);
            if (leagueIds is null) return Results.NotFound();
            return Results.Ok(await DraftStats.ComputeAsync(db, leagueIds, me.DiscordId(), ct));
        });
    }
}
