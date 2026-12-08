using System.Text.RegularExpressions;
using DraftLeague.Web.Api;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Each season is its own league. The newest league (latest CreatedAt, then
/// highest Id) is the current season the site runs; older leagues, including
/// imported ones whose ids are higher, stay as history, still readable (e.g.
/// by the Stats season filter).
/// </summary>
public static class Seasons
{
    public sealed record Season(int Id, string Name, bool Current);

    public sealed record CreateResult(Season? Season, string? Error);

    public sealed record DeleteResult(bool Found, string? Error, string? Backup);

    public const string OnlySeasonError = "The only season can't be deleted.";
    public const string DraftUnderWayError = "Abort its draft first.";
    public const string ConfirmError = "Type the season's name to delete it.";

    private const string BackupsFolder = "backups";
    private const string BackupTimeFormat = "yyyyMMdd-HHmmss";
    private static readonly Regex NonSlug = new("[^a-z0-9]+", RegexOptions.Compiled);

    public const string ImportedError = "This season is imported history; its results are final.";

    /// <summary>Whether the league is an imported, frozen season.</summary>
    public static Task<bool> IsImportedAsync(AppDbContext db, int leagueId, CancellationToken ct = default) =>
        db.Leagues.AnyAsync(l => l.Id == leagueId && l.Imported, ct);

    /// <summary>Whether the draft belongs to an imported, frozen season.</summary>
    public static Task<bool> IsDraftImportedAsync(AppDbContext db, int draftId, CancellationToken ct = default) =>
        db.Drafts.AnyAsync(d => d.Id == draftId && d.League.Imported, ct);

    /// <summary>Leagues newest first; the first is the current season.</summary>
    public static IQueryable<League> NewestFirst(AppDbContext db) =>
        db.Leagues.OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id);

    /// <summary>League ids newest first, for composing as a subquery.</summary>
    public static IQueryable<int> IdsNewestFirst(AppDbContext db) =>
        NewestFirst(db).Select(l => l.Id);

    /// <summary>The current season's league id, or null when there is no league.</summary>
    public static Task<int?> CurrentIdAsync(AppDbContext db, CancellationToken ct = default) =>
        NewestFirst(db).Select(l => (int?)l.Id).FirstOrDefaultAsync(ct);

    /// <summary>
    /// The league one season selection names: null or empty for the current season,
    /// else a league id. Null when it names no season.
    /// </summary>
    public static async Task<int?> LeagueIdAsync(
        AppDbContext db,
        string? season,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(season))
            return await CurrentIdAsync(db, ct);
        return int.TryParse(season, out var id) && await db.Leagues.AnyAsync(l => l.Id == id, ct) ? id : null;
    }

    /// <summary>The current season's teams.</summary>
    public static IQueryable<Team> CurrentTeams(AppDbContext db) =>
        db.Teams.Where(t => t.LeagueId == IdsNewestFirst(db).First());

    /// <summary>The current season's pool.</summary>
    public static IQueryable<PokemonEntry> CurrentPool(AppDbContext db) =>
        db.Pokemon.Where(p => p.LeagueId == IdsNewestFirst(db).First());

    /// <summary>The current season's draft, or null when there is none.</summary>
    public static Task<Draft?> CurrentDraftAsync(AppDbContext db, CancellationToken ct = default) =>
        db.Drafts.Where(d => d.LeagueId == IdsNewestFirst(db).First()).FirstOrDefaultAsync(ct);

    /// <summary>Each league's season number: 1 for the oldest, counting up by CreatedAt, then Id.</summary>
    public static async Task<Dictionary<int, int>> NumbersAsync(AppDbContext db, CancellationToken ct = default)
    {
        var oldestFirst = await db.Leagues.OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).Select(l => l.Id).ToListAsync(ct);
        return oldestFirst.Select((id, i) => (id, number: i + 1)).ToDictionary(x => x.id, x => x.number);
    }

    /// <summary>Every season, current first, then older ones newest first.</summary>
    public static async Task<List<Season>> ListAsync(AppDbContext db, CancellationToken ct = default)
    {
        var leagues = await NewestFirst(db).Select(l => new { l.Id, l.Name }).ToListAsync(ct);
        return leagues.Select((l, i) => new Season(l.Id, l.Name, i == 0)).ToList();
    }

    /// <summary>
    /// Starts the next season: a new league carrying the current one's rules,
    /// settings, pool (none of it drafted) and pokédex (tiers included), with a fresh
    /// not-started draft.
    /// Refused while the current season's draft is still under way.
    /// </summary>
    public static async Task<CreateResult> CreateNextAsync(
        AppDbContext db,
        string? name,
        CancellationToken ct = default)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new(null, "Name the new season.");
        if (await db.Leagues.AnyAsync(l => l.Name == trimmed, ct))
            return new(null, $"A season named \"{trimmed}\" already exists.");

        var currentId = await CurrentIdAsync(db, ct);
        if (currentId is null)
            return new(null, "There is no season to follow.");
        var current = await db.Leagues
            .Include(l => l.TierRules)
            .Include(l => l.Pool)
            .Include(l => l.Draft)
            .AsSplitQuery()
            .FirstAsync(l => l.Id == currentId, ct);
        if (current.Draft is { State: DraftState.Running or DraftState.Paused })
            return new(null, "Finish the current draft first.");

        var next = new League
        {
            Name = trimmed,
            Description = current.Description,
            OwnerId = current.OwnerId,
            PickTimerSeconds = current.PickTimerSeconds,
            SeasonWeeks = current.SeasonWeeks,
            TierRules = current.TierRules
                .Select(r => new TierRule { Tier = r.Tier, SlotsPerTeam = r.SlotsPerTeam, OptionsOffered = r.OptionsOffered })
                .ToList(),
            Pool = current.Pool.Select(CopyUndrafted).ToList(),
            Draft = new Draft(),
        };
        db.Leagues.Add(next);
        var dex = await db.Pokedex.AsNoTracking().Where(p => p.LeagueId == currentId).ToListAsync(ct);
        db.Pokedex.AddRange(dex.Select(p => CopyPokedexEntry(p, next)));
        var bans = await db.LeagueBans.AsNoTracking().Where(x => x.LeagueId == currentId).ToListAsync(ct);
        db.LeagueBans.AddRange(bans.Select(x => new LeagueBan
        {
            League = next,
            Kind = x.Kind,
            ShowdownId = x.ShowdownId,
            Banned = x.Banned,
        }));
        await db.SaveChangesAsync(ct);
        return new(new Season(next.Id, next.Name, true), null);
    }

    private static PokemonEntry CopyUndrafted(PokemonEntry p)
    {
        var copy = new PokemonEntry { Name = p.Name, Tier = p.Tier };
        copy.CopyProfile(p);
        return copy;
    }

    private static PokedexEntry CopyPokedexEntry(PokedexEntry p, League league)
    {
        var copy = new PokedexEntry { League = league, Name = p.Name, Tier = p.Tier };
        copy.CopyProfile(p);
        return copy;
    }

    /// <summary>Where a deletion's database backup goes: beside the history folder, in the data root.</summary>
    public static string BackupFolder(IConfiguration config) =>
        Path.Combine(Path.GetDirectoryName(SeasonHistoryImporter.RootFor(config))!, BackupsFolder);

    /// <summary>
    /// Deletes a season and everything in it, once <paramref name="confirmName"/> matches its name.
    /// The whole database is copied to <paramref name="backupFolder"/> first. Refused for the only
    /// season and while its draft is under way. When the current season goes, the next newest
    /// becomes current.
    /// </summary>
    public static async Task<DeleteResult> DeleteAsync(
        AppDbContext db,
        int leagueId,
        string? confirmName,
        string backupFolder,
        CancellationToken ct = default)
    {
        var league = await db.Leagues
            .Where(l => l.Id == leagueId)
            .Select(l => new { l.Name, DraftId = (int?)l.Draft!.Id, DraftState = (DraftState?)l.Draft.State })
            .FirstOrDefaultAsync(ct);
        if (league is null)
            return new(false, null, null);
        if (confirmName?.Trim() != league.Name)
            return new(true, ConfirmError, null);
        if (!await db.Leagues.AnyAsync(l => l.Id != leagueId, ct))
            return new(true, OnlySeasonError, null);
        if (league.DraftState is DraftState.Running or DraftState.Paused)
            return new(true, DraftUnderWayError, null);

        var backup = await BackupAsync(db, backupFolder, league.Name, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ScheduleApi.ResetSeasonAsync(db, leagueId, league.DraftId ?? 0, ct);
        await db.TierRules.Where(r => r.LeagueId == leagueId).ExecuteDeleteAsync(ct);
        await db.Pokemon.Where(p => p.LeagueId == leagueId).ExecuteDeleteAsync(ct);
        await db.Pokedex.Where(p => p.LeagueId == leagueId).ExecuteDeleteAsync(ct);
        await db.LeagueBans.Where(x => x.LeagueId == leagueId).ExecuteDeleteAsync(ct);
        await db.Leagues.Where(l => l.Id == leagueId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return new(true, null, backup);
    }

    private static async Task<string> BackupAsync(AppDbContext db, string folder, string name, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var slug = NonSlug.Replace(name.ToLowerInvariant(), "-").Trim('-');
        var path = Path.Combine(folder, $"draftleague-{DateTime.UtcNow.ToString(BackupTimeFormat)}-before-deleting-{slug}.db");
        await db.Database.ExecuteSqlAsync($"VACUUM INTO {path}", ct);
        return path;
    }
}
