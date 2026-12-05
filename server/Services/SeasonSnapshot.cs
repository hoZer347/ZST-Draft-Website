using System.Text.RegularExpressions;
using DraftLeague.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Builds the JSON season snapshot (every team's draft picks and skips, and every match's
/// stored replay + captured team builds), shared by the download endpoint and the
/// daily auto-snapshot background job. The restore endpoint reads exactly this shape.
/// </summary>
public static partial class SeasonSnapshot
{
    private const string FilePrefix = "draft-snapshot-league";
    private const string DateFormat = "yyyy-MM-dd";

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlugRun();

    /// <summary>The label trimmed, or null when it is blank.</summary>
    public static string? CleanLabel(string? label) => string.IsNullOrWhiteSpace(label) ? null : label.Trim();

    /// <summary>
    /// The snapshot's file name: named by its label when it has one (so a labelled
    /// archive is never overwritten by a daily save), else by the Eastern date.
    /// </summary>
    public static string FileName(int leagueId, string? label, DateTime easternNow)
    {
        var slug = NonSlugRun().Replace(CleanLabel(label)?.ToLowerInvariant() ?? "", "-").Trim('-');
        return $"{FilePrefix}{leagueId}-{(slug.Length > 0 ? slug : easternNow.ToString(DateFormat))}.json";
    }

    /// <returns>The snapshot object (JSON-serialisable), or null if the league is gone.</returns>
    public static async Task<object?> BuildAsync(AppDbContext db, int leagueId, string? label = null, CancellationToken ct = default)
    {
        var league = await db.Leagues.FirstOrDefaultAsync(l => l.Id == leagueId, ct);
        if (league is null) return null;

        var teams = await db.Teams.Where(t => t.LeagueId == leagueId)
            .Select(t => new { t.Id, t.CoachId, t.CoachName, t.PlayoffSeed }).ToListAsync(ct);

        var picks = await db.Picks
            .Where(p => p.Team.LeagueId == leagueId)
            .OrderBy(p => p.TeamId).ThenBy(p => p.PickNumber)
            .Select(p => new
            {
                p.TeamId, p.PickNumber, tier = p.Tier.ToString(), p.TeraType,
                pokemon = p.PokemonEntry.Name, p.PokemonEntry.Sprite, p.PokemonEntry.DexNumber,
                p.OtherOptions, p.WasAutoPick, // the passed-options run + auto-pick flag, for the pick feed
                p.WasReroll, p.ReplacedAt, p.MadeAt, p.TurnStartedAt,
            }).ToListAsync(ct);

        var skips = await db.DraftSkips
            .Where(s => s.Team.LeagueId == leagueId)
            .OrderBy(s => s.AfterPickNumber).ThenBy(s => s.Id)
            .Select(s => new { s.TeamId, s.AfterPickNumber, s.WasAuto, s.OtherOptions, s.MadeAt, s.TurnStartedAt })
            .ToListAsync(ct);

        var passed = await db.PassedOptions
            .Where(o => o.Team.LeagueId == leagueId)
            .OrderBy(o => o.Id)
            .Select(o => new
            {
                o.TeamId, pokemon = o.PokemonEntry.Name, o.PokemonEntry.Sprite, o.PokemonEntry.DexNumber,
                pickNumber = o.Pick == null ? (int?)null : o.Pick.PickNumber,
            })
            .ToListAsync(ct);

        var matches = await db.Matches.Where(m => m.LeagueId == leagueId)
            .OrderBy(m => m.Week).ThenBy(m => m.Id)
            .Select(m => new
            {
                m.Id, m.Week, m.ScheduledFor, m.HomeTeamId, m.AwayTeamId,
                result = m.Result.ToString(), m.HomeScore, m.AwayScore,
                m.ReplayUrl, m.ReplayLog, m.ReplayHomeSide, m.HomeTeamExport, m.AwayTeamExport, m.PlayoffRound, m.PlayoffSlot,
                m.HomePlayerId, m.AwayPlayerId, m.HomePlayerName, m.AwayPlayerName,
            }).ToListAsync(ct);

        return new
        {
            league = league.Name, leagueId, label = CleanLabel(label), capturedAt = DateTimeOffset.UtcNow,
            fileName = FileName(leagueId, label, SnapshotScheduler.EasternNow()),
            teams, picks, skips, passed, matches,
        };
    }
}
