using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

public static class PowerRankingsApi
{
    public static void MapPowerRankingsApi(this WebApplication app, string? corsPolicy = null)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        if (corsPolicy is not null) api.RequireCors(corsPolicy);

        api.MapGet("/leagues/{leagueId:int}/power-rankings", async (
            int leagueId, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
        {
            if (!await db.Leagues.AnyAsync(l => l.Id == leagueId, ct)) return Results.NotFound();

            var ranked = await PowerRankings.RankAsync(db, leagueId, ct);
            var myTeamId = ranked.FirstOrDefault(r => r.Standing.CoachId == me.DiscordId())?.Standing.TeamId;
            var avatars = await ScheduleApi.TeamAvatarsAsync(db, ranked.Select(r => (r.Standing.TeamId, r.Standing.CoachId)), ct);

            return Results.Ok(new
            {
                leagueId,
                myTeamId,
                rankings = ranked.Select(r => new
                {
                    teamId = r.Standing.TeamId,
                    trainer = r.Standing.CoachName,
                    avatarUrl = avatars[r.Standing.TeamId],
                    wins = r.Standing.Wins,
                    losses = r.Standing.Losses,
                    draws = r.Standing.Draws,
                    standingsRank = r.StandingsRank,
                    winPct = r.WinPct,
                    oppWinPct = r.OppWinPct,
                    oppOppWinPct = r.OppOppWinPct,
                    power = r.Power,
                }),
            });
        });
    }
}
