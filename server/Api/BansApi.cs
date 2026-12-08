using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

public sealed record BanRequest(bool Banned);

/// <summary>
/// The league's move and item bans. The format defines each entry's default; a season stores
/// only the entries it flips (<see cref="LeagueBan"/>). The battle server reads the current
/// season's effective bans anonymously; the Tier Shifts tab reads and (for admins) edits any
/// season's, chosen by the <c>season</c> query like the Tiering tab.
/// </summary>
public static class BansApi
{
    private const string CatalogUnavailable = "The move and item list is unavailable";
    private const string UnknownKindError = "Unknown kind";
    private const string UnknownIdError = "Unknown move or item";
    private const int NoSprite = -1;

    public static void MapBansApi(this WebApplication app, string? corsPolicy = null)
    {
        app.MapGet("/api/showdown/bans", async (AppDbContext db, IBanCatalog catalog, CancellationToken ct) =>
        {
            if (await catalog.GetAsync(ct) is not { } cat) return Results.Json(Unavailable(), statusCode: StatusCodes.Status503ServiceUnavailable);
            var leagueId = await Seasons.CurrentIdAsync(db, ct);
            var overrides = await OverridesAsync(db, leagueId, ct);

            var banned = new Dictionary<string, List<string>> { [LeagueBan.MoveKind] = [], [LeagueBan.ItemKind] = [] };
            var unbanned = new Dictionary<string, List<string>> { [LeagueBan.MoveKind] = [], [LeagueBan.ItemKind] = [] };
            Sort(LeagueBan.MoveKind, cat.Moves, overrides, banned, unbanned);
            Sort(LeagueBan.ItemKind, cat.Items, overrides, banned, unbanned);
            return Results.Ok(new
            {
                banned = new { moves = banned[LeagueBan.MoveKind], items = banned[LeagueBan.ItemKind] },
                unbanned = new { moves = unbanned[LeagueBan.MoveKind], items = unbanned[LeagueBan.ItemKind] },
            });
        });

        var api = app.MapGroup("/api").RequireAuthorization();
        if (corsPolicy is not null) api.RequireCors(corsPolicy);

        api.MapGet("/bans", async (
            string? season,
            ClaimsPrincipal me,
            AppDbContext db,
            IBanCatalog catalog,
            CancellationToken ct) =>
        {
            if (await Seasons.LeagueIdAsync(db, season, ct) is not int leagueId) return Results.NotFound();
            if (await catalog.GetAsync(ct) is not { } cat) return Results.Json(Unavailable(), statusCode: StatusCodes.Status503ServiceUnavailable);

            var overrides = await OverridesAsync(db, leagueId, ct);
            var editable = await me.IsAdminAsync(db, ct) && !await Seasons.IsImportedAsync(db, leagueId, ct);
            return Results.Ok(new
            {
                editable,
                moves = cat.Moves.Select(e => MoveRow(e, Effective(overrides, LeagueBan.MoveKind, e))).ToList(),
                items = cat.Items.Select(e => ItemRow(e, Effective(overrides, LeagueBan.ItemKind, e))).ToList(),
            });
        });

        var admin = app.MapGroup("/api/admin").RequireAuthorization(p => p.RequireRole("admin"));
        if (corsPolicy is not null) admin.RequireCors(corsPolicy);

        admin.MapPut("/bans/{kind}/{id}", async (
            string kind,
            string id,
            BanRequest req,
            string? season,
            ClaimsPrincipal me,
            AppDbContext db,
            IBanCatalog catalog,
            TeambuilderTiers tiers,
            CancellationToken ct) =>
        {
            if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
            if (kind is not (LeagueBan.MoveKind or LeagueBan.ItemKind))
                return Results.BadRequest(new { error = UnknownKindError });
            if (await Seasons.LeagueIdAsync(db, season, ct) is not int leagueId) return Results.NotFound();
            if (await catalog.GetAsync(ct) is not { } cat) return Results.Json(Unavailable(), statusCode: StatusCodes.Status503ServiceUnavailable);

            var entry = (kind == LeagueBan.MoveKind ? cat.Moves : cat.Items).FirstOrDefault(e => e.Id == id);
            if (entry is null) return Results.NotFound(new { error = UnknownIdError });
            if (await Seasons.IsImportedAsync(db, leagueId, ct))
                return Results.Conflict(new { error = Seasons.ImportedError });

            var stored = await db.LeagueBans.FirstOrDefaultAsync(
                x => x.LeagueId == leagueId && x.Kind == kind && x.ShowdownId == id, ct);
            if (req.Banned == entry.Banned)
            {
                if (stored is not null) db.LeagueBans.Remove(stored);
            }
            else if (stored is null)
                db.LeagueBans.Add(new LeagueBan { LeagueId = leagueId, Kind = kind, ShowdownId = id, Banned = req.Banned });
            else
                stored.Banned = req.Banned;
            await db.SaveChangesAsync(ct);

            if (leagueId == await Seasons.CurrentIdAsync(db, ct)) tiers.Request();
            return Results.Ok(kind == LeagueBan.MoveKind ? MoveRow(entry, req.Banned) : ItemRow(entry, req.Banned));
        });
    }

    private static object Unavailable() => new { error = CatalogUnavailable };

    private static async Task<Dictionary<(string Kind, string Id), bool>> OverridesAsync(
        AppDbContext db,
        int? leagueId,
        CancellationToken ct) =>
        (await db.LeagueBans.AsNoTracking().Where(x => x.LeagueId == leagueId).ToListAsync(ct))
            .ToDictionary(x => (x.Kind, x.ShowdownId), x => x.Banned);

    private static bool Effective(Dictionary<(string Kind, string Id), bool> overrides, string kind, BanCatalogEntry e) =>
        overrides.TryGetValue((kind, e.Id), out var banned) ? banned : e.Banned;

    private static void Sort(
        string kind,
        IReadOnlyList<BanCatalogEntry> entries,
        Dictionary<(string Kind, string Id), bool> overrides,
        Dictionary<string, List<string>> banned,
        Dictionary<string, List<string>> unbanned)
    {
        foreach (var e in entries)
        {
            var effective = Effective(overrides, kind, e);
            if (effective) banned[kind].Add(e.Id);
            else if (e.Banned) unbanned[kind].Add(e.Id);
        }
    }

    private static object MoveRow(BanCatalogEntry e, bool banned) => new
    {
        id = e.Id,
        name = e.Name,
        banned,
        defaultBanned = e.Banned,
    };

    private static object ItemRow(BanCatalogEntry e, bool banned)
    {
        var sprite = BuildPageRenderer.ItemSprite(e.Id);
        return new
        {
            id = e.Id,
            name = e.Name,
            banned,
            defaultBanned = e.Banned,
            sprite = sprite == NoSprite ? (int?)null : sprite,
        };
    }
}
