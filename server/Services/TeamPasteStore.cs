using System.Globalization;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DraftLeague.Web.Services;

public enum PasteFileStatus { Ok, Missing, Invalid }

/// <summary>
/// Stores the team pastes of every season: the ones collected from Discord, the sheets and
/// match results (a file in the data root), and the teams recorded matches were played with.
/// </summary>
public static class TeamPasteStore
{
    public sealed record PasteFileGame(
        string? Season,
        int Week,
        int? PlayoffRound,
        int? PlayoffSlot,
        string? HomeCoachId,
        string? AwayCoachId,
        int Game,
        string? Side,
        string? How);

    public sealed record PasteFileEntry(
        string? Key,
        string? Source,
        string? Season,
        string? CoachId,
        string? AuthorId,
        string? Author,
        string? PostedAt,
        string? Url,
        string? Title,
        string? MessageUrl,
        string? Label,
        string? Export,
        IReadOnlyList<PasteFileGame>? Games);

    public sealed record PasteFile(int Schema, IReadOnlyList<PasteFileEntry>? Pastes);

    public sealed record PasteFileRead(PasteFileStatus Status, PasteFile? File = null, string? Error = null);

    public sealed record ImportCounts(int Pastes, int Links, int Unresolved, int Skipped = 0);

    public const int SchemaVersion = 1;
    public const string PastesFolder = "pastes";
    public const string PastesFile = "pastes.json";

    private const string BattleKeyFormat = "battle:{0}:{1}";
    private const string HomeSide = "home";
    private const string AwaySide = "away";
    private const string MegaPrefix = "mega ";
    private const string PrimalPrefix = "primal ";
    private const string MegaSuffix = "-Mega";
    private const string PrimalSuffix = "-Primal";
    private const char FormSeparator = '-';

    private static readonly string[] HyphenatedBases =
        ["ho-oh", "porygon-z", "jangmo-o", "hakamo-o", "kommo-o", "ting-lu", "chien-pao", "wo-chien", "chi-yu"];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static string FilePath(IConfiguration config) =>
        Path.Combine(Path.GetDirectoryName(SeasonHistoryImporter.RootFor(config)) ?? string.Empty, PastesFolder, PastesFile);

    public static async Task<PasteFileRead> ReadFileAsync(IConfiguration config, CancellationToken ct)
    {
        var path = FilePath(config);
        if (!File.Exists(path)) return new(PasteFileStatus.Missing);
        try
        {
            var file = JsonSerializer.Deserialize<PasteFile>(await File.ReadAllTextAsync(path, ct), JsonOptions);
            if (file is null) return new(PasteFileStatus.Invalid, Error: $"{PastesFile} is empty.");
            return file.Schema == SchemaVersion
                ? new(PasteFileStatus.Ok, file)
                : new(PasteFileStatus.Invalid, Error: $"{PastesFile} has unknown schema {file.Schema}.");
        }
        catch (JsonException ex)
        {
            return new(PasteFileStatus.Invalid, Error: $"{PastesFile} is not valid JSON: {ex.Message}");
        }
    }

    public static async Task<ImportCounts> ImportAsync(AppDbContext db, IConfiguration config, CancellationToken ct)
    {
        var read = await ReadFileAsync(config, ct);
        return read.File is null
            ? new(0, 0, 0)
            : await ImportAsync(db, read.File, ct);
    }

    /// <summary>Upserts every paste in the file by key, drops the collected ones it no longer lists, and syncs battle pastes.</summary>
    public static async Task<ImportCounts> ImportAsync(AppDbContext db, PasteFile file, CancellationToken ct)
    {
        var counts = await ApplyAsync(db, file, null, ct);
        foreach (var leagueId in await db.Leagues.Select(l => l.Id).ToListAsync(ct))
            await SyncBattleAsync(db, leagueId, ct);
        return counts;
    }

    /// <summary>Re-runs the file for one league, if the file is there, then syncs its battle pastes.</summary>
    public static async Task ImportLeagueAsync(AppDbContext db, IConfiguration config, int leagueId, CancellationToken ct)
    {
        var read = await ReadFileAsync(config, ct);
        if (read.File is not null) await ApplyAsync(db, read.File, leagueId, ct);
        await SyncBattleAsync(db, leagueId, ct);
    }

    /// <summary>One Battle paste per match side that has an export, kept in step with the matches.</summary>
    public static async Task SyncBattleAsync(AppDbContext db, int leagueId, CancellationToken ct)
    {
        var matches = await db.Matches
            .Where(m => m.LeagueId == leagueId)
            .Select(m => new
            {
                m.Id,
                m.ReportedAt,
                m.HomeTeamExport,
                m.AwayTeamExport,
                HomeCoachId = m.HomeTeam.CoachId,
                HomeCoachName = m.HomeTeam.CoachName,
                AwayCoachId = m.AwayTeam.CoachId,
                AwayCoachName = m.AwayTeam.CoachName,
            })
            .ToListAsync(ct);

        var wanted = new Dictionary<string, (int MatchId, string Side, string Export, DateTimeOffset? At, string CoachId, string CoachName)>();
        foreach (var m in matches)
        {
            if (m.HomeTeamExport is not null)
                wanted[BattleKey(m.Id, HomeSide)] = (m.Id, HomeSide, m.HomeTeamExport, m.ReportedAt, m.HomeCoachId, m.HomeCoachName);
            if (m.AwayTeamExport is not null)
                wanted[BattleKey(m.Id, AwaySide)] = (m.Id, AwaySide, m.AwayTeamExport, m.ReportedAt, m.AwayCoachId, m.AwayCoachName);
        }

        var existing = await db.TeamPastes
            .Where(p => p.LeagueId == leagueId && p.Source == PasteSource.Battle)
            .ToDictionaryAsync(p => p.SourceKey, ct);

        await using var tx = await BeginAsync(db, ct);
        var staleIds =existing.Values.Where(p => !wanted.ContainsKey(p.SourceKey)).Select(p => p.Id).ToList();
        if (staleIds.Count > 0)
        {
            await db.TeamPastes.Where(p => staleIds.Contains(p.Id)).ExecuteDeleteAsync(ct);
            foreach (var p in existing.Values.Where(p => staleIds.Contains(p.Id)).ToList())
            {
                db.Entry(p).State = EntityState.Detached;
                existing.Remove(p.SourceKey);
            }
        }

        var changedIds = existing.Values
            .Where(p => wanted[p.SourceKey].Export != p.Export)
            .Select(p => p.Id)
            .ToList();
        if (changedIds.Count > 0)
            await db.TeamPasteSets.Where(s => changedIds.Contains(s.TeamPasteId)).ExecuteDeleteAsync(ct);

        foreach (var (key, w) in wanted)
        {
            if (existing.TryGetValue(key, out var paste))
            {
                paste.CoachId = w.CoachId;
                paste.CoachName = w.CoachName;
                paste.PostedAt = w.At;
                if (paste.Export != w.Export)
                {
                    paste.Export = w.Export;
                    AddSets(paste, w.Export);
                }
                else if (!await db.TeamPasteGames.AnyAsync(g => g.TeamPasteId == paste.Id && g.MatchId == w.MatchId && g.Side == w.Side, ct))
                    paste.Games.Add(new TeamPasteGame { MatchId = w.MatchId, Side = w.Side, How = PasteLink.Battle });
                continue;
            }

            paste = new TeamPaste
            {
                LeagueId = leagueId,
                CoachId = w.CoachId,
                CoachName = w.CoachName,
                Source = PasteSource.Battle,
                SourceKey = key,
                PostedAt = w.At,
                Export = w.Export,
            };
            AddSets(paste, w.Export);
            paste.Games.Add(new TeamPasteGame { MatchId = w.MatchId, Side = w.Side, How = PasteLink.Battle });
            db.TeamPastes.Add(paste);
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    public static string SpeciesId(string species) => BuildPageRenderer.ToId(FormName(species));

    public static string BaseSpeciesId(string species)
    {
        var name = FormName(species).ToLowerInvariant();
        foreach (var hyphenated in HyphenatedBases)
            if (name == hyphenated || name.StartsWith(hyphenated + FormSeparator, StringComparison.Ordinal))
                return BuildPageRenderer.ToId(hyphenated);
        var dash = name.IndexOf(FormSeparator);
        return BuildPageRenderer.ToId(dash > 0 ? name[..dash] : name);
    }

    private static string FormName(string species)
    {
        var name = species.Trim();
        if (name.StartsWith(MegaPrefix, StringComparison.OrdinalIgnoreCase))
            return WithFormSuffix(name[MegaPrefix.Length..], MegaSuffix);
        if (name.StartsWith(PrimalPrefix, StringComparison.OrdinalIgnoreCase))
            return WithFormSuffix(name[PrimalPrefix.Length..], PrimalSuffix);
        return name;
    }

    private static string WithFormSuffix(string rest, string suffix)
    {
        var trimmed = rest.Trim();
        var space = trimmed.LastIndexOf(' ');
        var tail = space > 0 ? trimmed[(space + 1)..] : string.Empty;
        if (tail.Length == 1 && (char.ToLowerInvariant(tail[0]) is 'x' or 'y'))
            return trimmed[..space] + suffix + FormSeparator + tail;
        return trimmed + suffix;
    }

    private static string BattleKey(int matchId, string side) =>
        string.Format(CultureInfo.InvariantCulture, BattleKeyFormat, matchId, side);

    private static void AddSets(TeamPaste paste, string export)
    {
        var slot = 0;
        foreach (var set in BuildPageRenderer.Parse(export, _ => (null, null, null)))
            paste.Sets.Add(new TeamPasteSet
            {
                Slot = slot++,
                Species = set.Species,
                SpeciesId = SpeciesId(set.Species),
                BaseSpeciesId = BaseSpeciesId(set.Species),
                Item = set.Item,
                Ability = set.Ability,
                TeraType = set.Tera,
                Nature = set.Nature,
                Evs = set.Evs,
                Ivs = set.Ivs,
                Level = int.TryParse(set.Level, NumberStyles.None, CultureInfo.InvariantCulture, out var level) ? level : null,
                Moves = [.. set.Moves],
                Text = set.Raw,
            });
    }

    private static PasteSource? ParseSource(string? source) => source switch
    {
        "discord" => PasteSource.Discord,
        "sheet" => PasteSource.Sheet,
        "match-results" => PasteSource.MatchResults,
        _ => null,
    };

    private static PasteLink? ParseLink(string? how) => how switch
    {
        "team" => PasteLink.Team,
        "results" => PasteLink.Results,
        "sheet" => PasteLink.Sheet,
        "again" => PasteLink.Again,
        "reused" => PasteLink.Reused,
        "time" => PasteLink.Time,
        _ => null,
    };

    private readonly record struct MatchRow(int Id, int Week, int? Round, int? Slot, string HomeCoachId, string AwayCoachId);

    private static async Task<IDbContextTransaction?> BeginAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;

    private static async Task<ImportCounts> ApplyAsync(AppDbContext db, PasteFile file, int? onlyLeagueId, CancellationToken ct)
    {
        await using var tx = await BeginAsync(db, ct);
        var leagues = (await db.Leagues.AsNoTracking().Select(l => new { l.Id, l.Name }).ToListAsync(ct))
            .GroupBy(l => l.Name)
            .ToDictionary(g => g.Key, g => g.First().Id);

        var entries = new Dictionary<string, PasteFileEntry>();
        foreach (var e in file.Pastes ?? [])
            if (!string.IsNullOrEmpty(e.Key)) entries[e.Key] = e;

        var coachNames = (await db.Teams.AsNoTracking()
                .Select(t => new { t.LeagueId, t.CoachId, t.CoachName })
                .ToListAsync(ct))
            .GroupBy(t => (t.LeagueId, t.CoachId))
            .ToDictionary(g => g.Key, g => g.First().CoachName);

        var existing = await db.TeamPastes
            .Where(p => p.Source != PasteSource.Battle && (onlyLeagueId == null || p.LeagueId == onlyLeagueId))
            .ToDictionaryAsync(p => p.SourceKey, ct);
        await db.TeamPasteSets
            .Where(s => s.TeamPaste.Source != PasteSource.Battle && (onlyLeagueId == null || s.TeamPaste.LeagueId == onlyLeagueId))
            .ExecuteDeleteAsync(ct);
        await db.TeamPasteGames
            .Where(g => g.TeamPaste.Source != PasteSource.Battle && (onlyLeagueId == null || g.TeamPaste.LeagueId == onlyLeagueId))
            .ExecuteDeleteAsync(ct);

        var matchIndex = new Dictionary<int, Dictionary<(int, int?, int?, string, string), List<int>>>();
        async Task<Dictionary<(int, int?, int?, string, string), List<int>>> IndexAsync(int leagueId)
        {
            if (matchIndex.TryGetValue(leagueId, out var cached)) return cached;
            var rows = await db.Matches.AsNoTracking()
                .Where(m => m.LeagueId == leagueId)
                .OrderBy(m => m.Id)
                .Select(m => new MatchRow(m.Id, m.Week, m.PlayoffRound, m.PlayoffSlot, m.HomeTeam.CoachId, m.AwayTeam.CoachId))
                .ToListAsync(ct);
            var index = new Dictionary<(int, int?, int?, string, string), List<int>>();
            foreach (var r in rows)
            {
                var key = (r.Week, r.Round, r.Slot, r.HomeCoachId, r.AwayCoachId);
                if (!index.TryGetValue(key, out var ids)) index[key] = ids = [];
                ids.Add(r.Id);
            }
            return matchIndex[leagueId] = index;
        }

        int pastes = 0, links = 0, unresolved = 0, skipped = 0;
        var kept = new HashSet<string>();
        foreach (var (key, e) in entries)
        {
            var source = ParseSource(e.Source);
            if (source is null
                || e.Season is null
                || !leagues.TryGetValue(e.Season, out var leagueId)
                || e.CoachId is null
                || string.IsNullOrEmpty(e.Export))
            {
                skipped++;
                continue;
            }
            if (onlyLeagueId is not null && leagueId != onlyLeagueId) continue;

            kept.Add(key);
            if (!existing.TryGetValue(key, out var paste))
            {
                paste = new TeamPaste { LeagueId = leagueId, CoachId = e.CoachId, CoachName = e.CoachId, SourceKey = key, Export = e.Export };
                db.TeamPastes.Add(paste);
                existing[key] = paste;
            }
            paste.LeagueId = leagueId;
            paste.CoachId = e.CoachId;
            paste.CoachName = coachNames.GetValueOrDefault((leagueId, e.CoachId)) ?? e.Author ?? e.CoachId;
            paste.Source = source.Value;
            paste.Url = e.Url;
            paste.AuthorId = e.AuthorId;
            paste.AuthorName = e.Author;
            paste.PostedAt = DateTimeOffset.TryParse(e.PostedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            paste.Title = e.Title;
            paste.Label = e.Label;
            paste.MessageUrl = e.MessageUrl;
            paste.Export = e.Export;
            AddSets(paste, e.Export);
            pastes++;

            var linked = new HashSet<(int, string)>();
            foreach (var g in e.Games ?? [])
            {
                var gameLeague = g.Season is null ? leagueId : leagues.GetValueOrDefault(g.Season, 0);
                var how = ParseLink(g.How);
                if (gameLeague == 0
                    || how is null
                    || g.Side is not (HomeSide or AwaySide)
                    || g.HomeCoachId is null
                    || g.AwayCoachId is null
                    || g.Game < 1)
                {
                    unresolved++;
                    continue;
                }
                var index = await IndexAsync(gameLeague);
                if (!index.TryGetValue((g.Week, g.PlayoffRound, g.PlayoffSlot, g.HomeCoachId, g.AwayCoachId), out var ids)
                    || g.Game > ids.Count)
                {
                    unresolved++;
                    continue;
                }
                var matchId = ids[g.Game - 1];
                if (!linked.Add((matchId, g.Side))) continue;
                paste.Games.Add(new TeamPasteGame { MatchId = matchId, Side = g.Side, How = how.Value });
                links++;
            }
        }

        foreach (var (key, paste) in existing)
            if (!kept.Contains(key)) db.TeamPastes.Remove(paste);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return new(pastes, links, unresolved, skipped);
    }
}
