using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

public record RerollOfferRequest(int TeamId, int DropPickId);
public record RerollAcceptRequest(int TeamId, int PokemonEntryId);
public record RerollRejectRequest(int TeamId);

/// <summary>
/// The Reroll tab. While the round runs, everyone sees only who has decided; a
/// coach sees their own offer and choice. Once it completes, every entry is shown
/// in full: what was dropped, what was taken, and what was passed or rejected.
/// </summary>
public static class RerollApi
{
    public static void MapRerollApi(this WebApplication app, string? corsPolicy = null)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        if (corsPolicy is not null) api.RequireCors(corsPolicy);

        api.MapGet("/leagues/{leagueId:int}/reroll", async (int leagueId, ClaimsPrincipal me, AppDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var draft = await db.Drafts.FirstOrDefaultAsync(d => d.LeagueId == leagueId, ct);
            if (draft is null) return Results.NotFound();

            var discordId = me.DiscordId();
            var myTeamId = await db.Teams
                .Where(t => t.LeagueId == leagueId && t.CoachId == discordId)
                .Select(t => (int?)t.Id).FirstOrDefaultAsync(ct);

            var reroll = await db.Rerolls.AsNoTracking()
                .Include(r => r.Entries).ThenInclude(e => e.Team)
                .Include(r => r.Entries).ThenInclude(e => e.Offered).ThenInclude(o => o.PokemonEntry)
                .Include(r => r.Entries).ThenInclude(e => e.DroppedPick).ThenInclude(p => p!.PokemonEntry)
                .AsSplitQuery()
                .FirstOrDefaultAsync(r => r.LeagueId == leagueId, ct);

            var state = reroll?.State ?? RerollState.NotStarted;
            object[] entries;
            if (reroll is null || state == RerollState.NotStarted)
            {
                // Before the round, the seeds as they would stand now.
                entries = RerollEngine.Seeds(await Standings.RankAsync(db, leagueId, ct), reroll)
                    .Select((t, i) => (object)new { seed = i + 1, t.TeamId, coach = t.CoachName, coachId = t.CoachId, done = false })
                    .ToArray();
            }
            else
            {
                entries = reroll.Entries.OrderBy(e => e.Seed)
                    .Select(e => state == RerollState.Complete || e.TeamId == myTeamId
                        ? (object)new
                        {
                            e.Seed, e.TeamId, coach = e.Team.CoachName, coachId = e.Team.CoachId, done = e.Decision != RerollDecision.Pending,
                            tier = e.Tier?.ToString(), decision = e.Decision.ToString(),
                            offered = e.Offered.OrderBy(o => o.Id).Select(o => new
                            {
                                o.PokemonEntryId, o.PokemonEntry.Name, o.PokemonEntry.DexNumber, o.PokemonEntry.Sprite,
                                tier = o.Tier.ToString(), o.TeraType, o.Chosen,
                            }),
                            dropped = e.DroppedPick is { } d
                                ? new
                                {
                                    pickId = d.Id, d.PokemonEntry.Name, d.PokemonEntry.DexNumber, d.PokemonEntry.Sprite,
                                    tier = d.Tier.ToString(), d.TeraType,
                                }
                                : null,
                        }
                        : new { e.Seed, e.TeamId, coach = e.Team.CoachName, coachId = e.Team.CoachId, done = e.Decision != RerollDecision.Pending })
                    .ToArray();
            }

            // The caller's active roster, to choose which mon the reroll replaces.
            var mine = reroll?.Entries.FirstOrDefault(e => e.TeamId == myTeamId);
            var myRoster = state == RerollState.Running && mine?.Decision == RerollDecision.Pending
                ? await db.Picks
                    .Where(p => p.TeamId == myTeamId && p.ReplacedAt == null)
                    .OrderBy(p => p.Tier).ThenBy(p => p.PickNumber)
                    .Select(p => new
                    {
                        pickId = p.Id, p.PokemonEntry.Name, p.PokemonEntry.DexNumber, p.PokemonEntry.Sprite,
                        tier = p.Tier.ToString(), p.TeraType,
                    })
                    .ToListAsync(ct)
                : null;

            return Results.Ok(new
            {
                state = state.ToString(),
                draftComplete = draft.State == DraftState.Complete,
                isAdmin = await me.IsAdminAsync(db, ct),
                myTeamId,
                slots = RerollEngine.Slots,
                entries,
                myRoster,
                rosterKey = state == RerollState.Running && mine?.Decision == RerollDecision.Accepted
                    ? RerollEngine.RosterKey(config["Jwt:Key"]!, reroll!.Id, mine.TeamId)
                    : null,
            });
        });

        api.MapPost("/leagues/{leagueId:int}/reroll/offer", async (
            int leagueId, RerollOfferRequest req, ClaimsPrincipal me, RerollEngine engine, AppDbContext db, CancellationToken ct) =>
        {
            if (!await me.OwnsTeamAsync(db, req.TeamId, ct)) return Results.Forbid();
            return Reply(await engine.OfferAsync(leagueId, req.TeamId, req.DropPickId, ct));
        });

        api.MapPost("/leagues/{leagueId:int}/reroll/accept", async (
            int leagueId, RerollAcceptRequest req, ClaimsPrincipal me, RerollEngine engine, AppDbContext db, CancellationToken ct) =>
        {
            if (!await me.OwnsTeamAsync(db, req.TeamId, ct)) return Results.Forbid();
            return Reply(await engine.AcceptAsync(leagueId, req.TeamId, req.PokemonEntryId, ct));
        });

        api.MapPost("/leagues/{leagueId:int}/reroll/reject", async (
            int leagueId, RerollRejectRequest req, ClaimsPrincipal me, RerollEngine engine, AppDbContext db, CancellationToken ct) =>
        {
            if (!await me.OwnsTeamAsync(db, req.TeamId, ct)) return Results.Forbid();
            return Reply(await engine.RejectAsync(leagueId, req.TeamId, ct));
        });

        var admin = app.MapGroup("/api/admin").RequireAuthorization(p => p.RequireRole("admin"));
        if (corsPolicy is not null) admin.RequireCors(corsPolicy);

        admin.MapPost("/leagues/{leagueId:int}/reroll/start", async (int leagueId, ClaimsPrincipal me, RerollEngine engine, AppDbContext db, CancellationToken ct) =>
        {
            if (!await me.IsAdminAsync(db, ct)) return Results.Forbid();
            if (await Seasons.IsImportedAsync(db, leagueId, ct)) return Results.Conflict(new { error = Seasons.ImportedError });
            return Reply(await engine.StartAsync(leagueId, ct));
        });

        admin.MapPost("/leagues/{leagueId:int}/reroll/finish", async (int leagueId, ClaimsPrincipal me, RerollEngine engine, AppDbContext db, CancellationToken ct) =>
            await me.IsAdminAsync(db, ct) ? Reply(await engine.FinishAsync(leagueId, ct)) : Results.Forbid());

        admin.MapPost("/leagues/{leagueId:int}/reroll/abort", async (int leagueId, ClaimsPrincipal me, RerollEngine engine, AppDbContext db, CancellationToken ct) =>
            await me.IsAdminAsync(db, ct) ? Reply(await engine.AbortAsync(leagueId, ct)) : Results.Forbid());
    }

    private static IResult Reply(DraftActionResult r) => r.Ok ? Results.Ok() : Results.BadRequest(new { error = r.Error });
}
