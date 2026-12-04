using System.Linq.Expressions;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// The Stats table's rows: accrued battle stats per drafted mon, for one season
/// or every season combined. Combined, a mon one coach drafted in several seasons
/// is one row, its counts summed; tier, Tera and team come from its latest season.
/// Playoff games count unless left out, when their share is taken off each row.
/// </summary>
public static class SeasonStats
{
    public const string AllSeasons = "all";

    public sealed record Row(
        int PickId,
        int LeagueId,
        DateTimeOffset LeagueCreatedAt,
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
        int Crits);

    /// <summary>
    /// The league ids a season filter covers: null (the current season), "all", or
    /// a league id. Null when the filter names no season.
    /// </summary>
    public static async Task<IReadOnlyList<int>?> LeagueIdsAsync(
        AppDbContext db,
        string? season,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(season))
            return await Seasons.CurrentIdAsync(db, ct) is int current ? [current] : [];
        if (string.Equals(season, AllSeasons, StringComparison.OrdinalIgnoreCase))
            return await Seasons.IdsNewestFirst(db).ToListAsync(ct);
        if (int.TryParse(season, out var id) && await db.Leagues.AnyAsync(l => l.Id == id, ct))
            return [id];
        return null;
    }

    public static async Task<List<Row>> LoadAsync(
        AppDbContext db,
        IReadOnlyList<int> leagueIds,
        string? myDiscordId,
        bool includePlayoffs = true,
        CancellationToken ct = default)
    {
        var rows = await db.PokemonStats
            .Where(s => leagueIds.Contains(s.Pick.Team.LeagueId))
            .Select(Project<PokemonStat>(myDiscordId, includePlayoffs))
            .ToListAsync(ct);
        if (!includePlayoffs)
        {
            var playoff = await db.PlayoffStats
                .Where(s => leagueIds.Contains(s.Pick.Team.LeagueId))
                .Select(Project<PlayoffStat>(myDiscordId, includePlayoffs))
                .ToDictionaryAsync(r => r.PickId, ct);
            rows = rows.Select(r => playoff.TryGetValue(r.PickId, out var p) ? Subtract(r, p) : r).ToList();
        }
        rows = rows.Where(r => r.Gp > 0).ToList();
        return leagueIds.Count > 1 ? Combine(rows) : rows;
    }

    private static Expression<Func<T, Row>> Project<T>(string? myDiscordId, bool includePlayoffs)
        where T : MonStatTotals =>
        s => new Row(
            s.PickId,
            s.Pick.Team.LeagueId,
            s.Pick.Team.League.CreatedAt,
            s.Pick.Team.CoachId,
            s.Pick.PokemonEntry.Name,
            s.Pick.PokemonEntry.DexNumber,
            s.Pick.PokemonEntry.Sprite,
            s.Pick.Tier.ToString(),
            s.Pick.TeraType,
            s.Pick.TeamId,
            myDiscordId != null && s.Pick.Team.CoachId == myDiscordId,
            s.Pick.Team.CoachName,
            s.Pick.Team.Name,
            s.ActiveTurns,
            s.PlayedTurns,
            includePlayoffs ? s.Pick.Team.BattleTurns : s.Pick.Team.BattleTurns - s.Pick.Team.PlayoffBattleTurns,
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
            s.Crits);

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
    };

    /// <summary>One row per coach and mon, counts summed across seasons.</summary>
    public static List<Row> Combine(IEnumerable<Row> rows) => rows
        .GroupBy(r => (r.CoachId, Pokemon: r.Pokemon.ToLowerInvariant()))
        .Select(g =>
        {
            var latest = g.OrderByDescending(r => r.LeagueCreatedAt).ThenByDescending(r => r.LeagueId).First();
            return latest with
            {
                ActiveTurns = g.Sum(r => r.ActiveTurns),
                PlayedTurns = g.Sum(r => r.PlayedTurns),
                TeamTurns = g.Sum(r => r.TeamTurns),
                Gp = g.Sum(r => r.Gp),
                Starts = g.Sum(r => r.Starts),
                Finishes = g.Sum(r => r.Finishes),
                K = g.Sum(r => r.K),
                D = g.Sum(r => r.D),
                AllyKos = g.Sum(r => r.AllyKos),
                SelfKos = g.Sum(r => r.SelfKos),
                W = g.Sum(r => r.W),
                L = g.Sum(r => r.L),
                DealtDirect = g.Sum(r => r.DealtDirect),
                DealtIndirect = g.Sum(r => r.DealtIndirect),
                DealtAllyDirect = g.Sum(r => r.DealtAllyDirect),
                DealtAllyIndirect = g.Sum(r => r.DealtAllyIndirect),
                TakenDirect = g.Sum(r => r.TakenDirect),
                TakenIndirect = g.Sum(r => r.TakenIndirect),
                TakenSelf = g.Sum(r => r.TakenSelf),
                Recovered = g.Sum(r => r.Recovered),
                Healed = g.Sum(r => r.Healed),
                HealedEnemy = g.Sum(r => r.HealedEnemy),
                Crits = g.Sum(r => r.Crits),
            };
        })
        .ToList();
}
