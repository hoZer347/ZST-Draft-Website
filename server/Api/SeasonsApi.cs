using DraftLeague.Web.Data;
using DraftLeague.Web.Services;

namespace DraftLeague.Web.Api;

public static class SeasonsApi
{
    public sealed record NewSeasonRequest(string? Name);

    public static void MapSeasonsApi(this WebApplication app, string? corsPolicy = null)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        if (corsPolicy is not null) api.RequireCors(corsPolicy);

        api.MapGet("/seasons", async (AppDbContext db, CancellationToken ct) =>
            Results.Ok(await Seasons.ListAsync(db, ct)));

        var admin = app.MapGroup("/api/admin").RequireAuthorization(p => p.RequireRole("admin"));
        if (corsPolicy is not null) admin.RequireCors(corsPolicy);

        admin.MapPost("/seasons", async (NewSeasonRequest req, AppDbContext db, IDraftNotifier notifier, CancellationToken ct) =>
        {
            var result = await Seasons.CreateNextAsync(db, req.Name, ct);
            if (result.Season is null) return Results.BadRequest(new { error = result.Error });
            await notifier.PlayersChangedAsync(ct);
            return Results.Ok(result.Season);
        });
    }
}
