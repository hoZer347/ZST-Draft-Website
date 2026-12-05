using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Services;

namespace DraftLeague.Web.Api;

public static class PowerRankingsApi
{
    public static void MapPowerRankingsApi(this WebApplication app, string? corsPolicy = null)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        if (corsPolicy is not null) api.RequireCors(corsPolicy);

        api.MapGet("/power-rankings", async (ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
        {
            var myId = me.DiscordId();
            var ranked = await PowerRankings.RankAsync(db, ct);

            return Results.Ok(new
            {
                rankings = ranked.Select(r => new
                {
                    coachId = r.PlayerId,
                    leagueId = r.LeagueId,
                    trainer = r.Name,
                    avatarUrl = r.AvatarUrl,
                    wins = r.Wins,
                    losses = r.Losses,
                    draws = r.Draws,
                    standingsRank = r.StandingsRank,
                    winPct = r.WinPct,
                    oppWinPct = r.OppWinPct,
                    oppOppWinPct = r.OppOppWinPct,
                    power = r.Power,
                    seasons = r.Seasons,
                    mine = myId is not null && r.PlayerId == myId,
                }),
            });
        });
    }
}
