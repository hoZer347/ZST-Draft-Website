using System.Linq.Expressions;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// The Stats table's rows: accrued battle stats per drafted mon, for one season
/// or several. One row per pick, never merged across seasons; each row names its
/// league. Regular-season and playoff games each count unless left out: without
/// playoffs their share is taken off each row, without the regular season the rows
/// are the playoff share alone, and without both there are none.
/// </summary>
public static class SeasonStats
{
    public const string AllSeasons = "all";

    public sealed record Row(
        int PickId,
        int LeagueId,
        string LeagueName,
        string CoachId,
        string Pokemon,
        int Dex,
        string? Sprite,
        string Tier,
        string? Tera,
        int TeamId,
        bool Mine,
        string Trainer,
        string Team,
        int ActiveTurns,
        int PlayedTurns,
        int TeamTurns,
        int Gp,
        int Starts,
        int Finishes,
        int K,
        int D,
        int AllyKos,
        int SelfKos,
        int W,
        int L,
        double DealtDirect,
        double DealtIndirect,
        double DealtAllyDirect,
        double DealtAllyIndirect,
        double TakenDirect,
        double TakenIndirect,
        double TakenSelf,
        double Recovered,
        double Healed,
        double HealedEnemy,
        int Crits,
        int StartTurnTotal,
        int StartTurnGames);

    /// <summary>
    /// The league ids a season filter covers: null (the current season), "all", or
    /// a league id. Null when the filter names no season.
    /// </summary>
    public static async Task<IReadOnlyList<int>?> LeagueIdsAsync(
        AppDbContext db,
        string? season,
        CancellationToken ct = default)
    {
        if (string.Equals(season, AllSeasons, StringComparison.OrdinalIgnoreCase))
            return await Seasons.IdsNewestFirst(db).ToListAsync(ct);
        if (await Seasons.LeagueIdAsync(db, season, ct) is int id)
            return [id];
        return string.IsNullOrEmpty(season) ? [] : null;
    }

    public static async Task<List<Row>> LoadAsync(
        AppDbContext db,
        IReadOnlyList<int> leagueIds,
        string? myDiscordId,
        bool includeRegular = true,
        bool includePlayoffs = true,
        CancellationToken ct = default)
    {
        if (!includeRegular && !includePlayoffs)
            return [];
        if (!includeRegular)
        {
            var playoffOnly = await db.PlayoffStats
                .Where(s => leagueIds.Contains(s.Pick.Team.LeagueId))
                .Select(Project<PlayoffStat>(myDiscordId, includeRegular, includePlayoffs))
                .ToListAsync(ct);
            return playoffOnly.Where(r => r.Gp > 0).ToList();
        }
        var rows = await db.PokemonStats
            .Where(s => leagueIds.Contains(s.Pick.Team.LeagueId))
            .Select(Project<PokemonStat>(myDiscordId, includeRegular, includePlayoffs))
            .ToListAsync(ct);
        if (!includePlayoffs)
        {
            var playoff = await db.PlayoffStats
                .Where(s => leagueIds.Contains(s.Pick.Team.LeagueId))
                .Select(Project<PlayoffStat>(myDiscordId, includeRegular, includePlayoffs))
                .ToDictionaryAsync(r => r.PickId, ct);
            rows = rows.Select(r => playoff.TryGetValue(r.PickId, out var p) ? Subtract(r, p) : r).ToList();
        }
        return rows.Where(r => r.Gp > 0).ToList();
    }

    private static Expression<Func<T, Row>> Project<T>(
        string? myDiscordId,
        bool includeRegular,
        bool includePlayoffs)
        where T : MonStatTotals =>
        s => new Row(
            s.PickId,
            s.Pick.Team.LeagueId,
            s.Pick.Team.League.Name,
            s.Pick.Team.CoachId,
            s.Pick.PokemonEntry.Name,
            s.Pick.PokemonEntry.DexNumber,
            s.Pick.PokemonEntry.Sprite,
            s.Pick.PokemonEntry.Tier.ToString(),
            s.Pick.TeraType,
            s.Pick.TeamId,
            myDiscordId != null && s.Pick.Team.CoachId == myDiscordId,
            s.Pick.Team.CoachName,
            s.Pick.Team.Name,
            s.ActiveTurns,
            s.PlayedTurns,
            !includeRegular ? s.Pick.Team.PlayoffBattleTurns
                : includePlayoffs ? s.Pick.Team.BattleTurns
                : s.Pick.Team.BattleTurns - s.Pick.Team.PlayoffBattleTurns,
            s.GamesPlayed,
            s.Starts,
            s.Finishes,
            s.Kills,
            s.Deaths,
            s.AlliesKoed,
            s.SelfKos,
            s.Wins,
            s.Losses,
            s.DamageDealtDirect,
            s.DamageDealtIndirect,
            s.DamageDealtAllyDirect,
            s.DamageDealtAllyIndirect,
            s.DamageTakenDirect,
            s.DamageTakenIndirect,
            s.DamageTakenSelf,
            s.HpRecovered,
            s.HpHealed,
            s.HpHealedEnemy,
            s.Crits,
            s.StartTurnTotal,
            s.StartTurnGames);

    /// <summary>A row less its playoff share. Team turns already exclude playoffs.</summary>
    private static Row Subtract(Row all, Row playoff) => all with
    {
        ActiveTurns = all.ActiveTurns - playoff.ActiveTurns,
        PlayedTurns = all.PlayedTurns - playoff.PlayedTurns,
        Gp = all.Gp - playoff.Gp,
        Starts = all.Starts - playoff.Starts,
        Finishes = all.Finishes - playoff.Finishes,
        K = all.K - playoff.K,
        D = all.D - playoff.D,
        AllyKos = all.AllyKos - playoff.AllyKos,
        SelfKos = all.SelfKos - playoff.SelfKos,
        W = all.W - playoff.W,
        L = all.L - playoff.L,
        DealtDirect = all.DealtDirect - playoff.DealtDirect,
        DealtIndirect = all.DealtIndirect - playoff.DealtIndirect,
        DealtAllyDirect = all.DealtAllyDirect - playoff.DealtAllyDirect,
        DealtAllyIndirect = all.DealtAllyIndirect - playoff.DealtAllyIndirect,
        TakenDirect = all.TakenDirect - playoff.TakenDirect,
        TakenIndirect = all.TakenIndirect - playoff.TakenIndirect,
        TakenSelf = all.TakenSelf - playoff.TakenSelf,
        Recovered = all.Recovered - playoff.Recovered,
        Healed = all.Healed - playoff.Healed,
        HealedEnemy = all.HealedEnemy - playoff.HealedEnemy,
        Crits = all.Crits - playoff.Crits,
        StartTurnTotal = all.StartTurnTotal - playoff.StartTurnTotal,
        StartTurnGames = all.StartTurnGames - playoff.StartTurnGames,
    };
}
