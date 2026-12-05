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

        admin.MapPost("/seasons", async (
            NewSeasonRequest req,
            AppDbContext db,
            IDraftNotifier notifier,
            TeambuilderTiers teambuilderTiers,
            CancellationToken ct) =>
        {
            var result = await Seasons.CreateNextAsync(db, req.Name, ct);
            if (result.Season is null) return Results.BadRequest(new { error = result.Error });
            await notifier.PlayersChangedAsync(ct);
            teambuilderTiers.Request();
            return Results.Ok(result.Season);
        });

        admin.MapDelete("/seasons/{id:int}", async (
            int id,
            string? confirm,
            AppDbContext db,
            IConfiguration config,
            IDraftNotifier notifier,
            TeambuilderTiers teambuilderTiers,
            CancellationToken ct) =>
        {
            var result = await Seasons.DeleteAsync(db, id, confirm, Seasons.BackupFolder(config), ct);
            if (!result.Found) return Results.NotFound();
            if (result.Error is not null) return Results.BadRequest(new { error = result.Error });
            await notifier.PlayersChangedAsync(ct);
            teambuilderTiers.Request();
            return Results.Ok(new { backup = result.Backup });
        });

        admin.MapGet("/seasons/importable", async (SeasonHistoryImporter importer, CancellationToken ct) =>
            Results.Ok(await importer.ListAsync(ct)));

        admin.MapPost("/seasons/import/{slug}", async (string slug, SeasonHistoryImporter importer, CancellationToken ct) =>
        {
            var result = await importer.ImportAsync(slug, ct);
            return result.Outcome switch
            {
                ImportOutcome.NotFound => Results.NotFound(),
                ImportOutcome.Invalid => Results.BadRequest(new
                {
                    error = "The season file breaks the import rules.",
                    problems = result.Problems,
                }),
                _ => Results.Ok(new
                {
                    leagueId = result.LeagueId,
                    name = result.Name,
                    teams = result.Teams,
                    picks = result.Picks,
                    skips = result.Skips,
                    swaps = result.Swaps,
                    matches = result.Matches,
                    replays = result.Replays,
                }),
            };
        });
    }
}
