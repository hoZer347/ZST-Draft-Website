using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

public static class PastesApi
{
    public static void MapPastesApi(this WebApplication app, string? corsPolicy = null)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        if (corsPolicy is not null) api.RequireCors(corsPolicy);

        var admin = app.MapGroup("/api/admin").RequireAuthorization(p => p.RequireRole("admin"));
        if (corsPolicy is not null) admin.RequireCors(corsPolicy);

        admin.MapPost("/pastes/import", async (AppDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var read = await TeamPasteStore.ReadFileAsync(config, ct);
            if (read.Status == PasteFileStatus.Missing) return Results.NotFound();
            if (read.File is null) return Results.BadRequest(new { error = read.Error });
            var counts = await TeamPasteStore.ImportAsync(db, read.File, ct);
            return Results.Ok(new
            {
                pastes = counts.Pastes,
                links = counts.Links,
                unresolved = counts.Unresolved,
                skipped = counts.Skipped,
            });
        });

        api.MapGet("/pastes", async (
            string? season, string? coach, string? species, int? matchId, string? source,
            AppDbContext db, CancellationToken ct) =>
        {
            var query = db.TeamPastes.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(season))
            {
                var seasonName = season.Trim();
                query = int.TryParse(seasonName, out var leagueId)
                    ? query.Where(p => p.LeagueId == leagueId || p.League.Name == seasonName)
                    : query.Where(p => p.League.Name == seasonName);
            }
            if (!string.IsNullOrWhiteSpace(coach))
            {
                var coachId = coach.Trim();
                query = query.Where(p => p.CoachId == coachId);
            }
            if (!string.IsNullOrWhiteSpace(species))
            {
                var id = TeamPasteStore.SpeciesId(species);
                query = query.Where(p => p.Sets.Any(s => s.SpeciesId == id || s.BaseSpeciesId == id));
            }
            if (matchId is { } mid) query = query.Where(p => p.Games.Any(g => g.MatchId == mid));
            if (!string.IsNullOrWhiteSpace(source))
            {
                if (!Enum.TryParse<PasteSource>(source.Replace("-", ""), true, out var parsed))
                    return Results.BadRequest(new { error = $"Unknown source. Use {string.Join(", ", Enum.GetNames<PasteSource>())}." });
                query = query.Where(p => p.Source == parsed);
            }

            var rows = await query
                .OrderBy(p => p.PostedAt)
                .ThenBy(p => p.Id)
                .Select(p => new
                {
                    id = p.Id,
                    leagueId = p.LeagueId,
                    season = p.League.Name,
                    coachId = p.CoachId,
                    coachName = p.CoachName,
                    source = p.Source.ToString(),
                    url = p.Url,
                    postedAt = p.PostedAt,
                    title = p.Title,
                    label = p.Label,
                    export = p.Export,
                    sets = p.Sets.OrderBy(s => s.Slot).Select(s => new
                    {
                        slot = s.Slot,
                        species = s.Species,
                        speciesId = s.SpeciesId,
                        baseSpeciesId = s.BaseSpeciesId,
                        item = s.Item,
                        ability = s.Ability,
                        teraType = s.TeraType,
                        nature = s.Nature,
                        evs = s.Evs,
                        ivs = s.Ivs,
                        level = s.Level,
                        moves = s.Moves,
                    }),
                    games = p.Games.OrderBy(g => g.MatchId).ThenBy(g => g.Side).Select(g => new
                    {
                        matchId = g.MatchId,
                        side = g.Side,
                        how = g.How.ToString(),
                        week = g.Match.Week,
                        playoffRound = g.Match.PlayoffRound,
                        playoffSlot = g.Match.PlayoffSlot,
                    }),
                })
                .ToListAsync(ct);
            return Results.Ok(rows);
        });
    }
}
