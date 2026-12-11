using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DraftLeague.Web.Api;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Match = DraftLeague.Web.Models.Match;

namespace DraftLeague.Web.Services;

public enum ImportOutcome { Imported, NotFound, Invalid }

/// <summary>What an import did, or why it did not: <see cref="Problems"/> is filled for <see cref="ImportOutcome.Invalid"/>.</summary>
public sealed record ImportResult(
    ImportOutcome Outcome,
    int LeagueId = 0,
    string Name = "",
    int Teams = 0,
    int Picks = 0,
    int Skips = 0,
    int Swaps = 0,
    int Matches = 0,
    int Replays = 0,
    IReadOnlyList<string>? Problems = null);

/// <summary>A season folder under the history root that holds a season.json.</summary>
public sealed record Importable(string Slug, string Name, bool Imported);

/// <summary>
/// Builds one finished past season, played off the site, from its season folder:
/// the league, its pool, teams, draft, swaps and every match, scored and scraped
/// from the saved replays the same way a live report is.
/// </summary>
public sealed class SeasonHistoryImporter(
    AppDbContext db,
    ReplayScorer scorer,
    MatchStatsRecorder recorder,
    IConfiguration config,
    ILogger<SeasonHistoryImporter> log)
{
    private const string RootKey = "History:Root";
    private const string ManifestFile = "season.json";
    private const string DefaultRootFolder = "DraftLeague";
    private const string DefaultRootSubfolder = "seasons";
    private const string ReplayUrlFormat = "/api/matches/{0}/replay";
    private const string ResultNames = "HomeWin, AwayWin or Draw";
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ssZ";

    private static readonly string TierNames = string.Join(", ", Enum.GetNames<Tier>());

    private static readonly Regex SlugPattern = new(@"^[A-Za-z0-9-]+\z", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<ImportResult> ImportAsync(string slug, CancellationToken ct)
    {
        if (!SlugPattern.IsMatch(slug)) return new(ImportOutcome.NotFound);
        var seasonDir = Path.Combine(Root(), slug);
        var manifest = Path.Combine(seasonDir, ManifestFile);
        if (!File.Exists(manifest)) return new(ImportOutcome.NotFound);

        SeasonFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SeasonFile>(await File.ReadAllTextAsync(manifest, ct), JsonOptions);
        }
        catch (JsonException ex)
        {
            return Invalid([$"{ManifestFile} is not valid JSON: {ex.Message}"]);
        }
        if (file is null) return Invalid([$"{ManifestFile} is empty."]);

        var current = await Seasons.NewestFirst(db).AsNoTracking().FirstOrDefaultAsync(ct);
        var problems = Normalise(file);
        var logs = new Dictionary<int, string>();
        var trimmedName = file.Name?.Trim();
        var playedOnSite = !string.IsNullOrEmpty(trimmedName)
            && trimmedName != current?.Name
            && await db.Leagues.AnyAsync(l => l.Name == trimmedName && !l.Imported, ct);
        Validate(file, seasonDir, current, playedOnSite, problems, logs);
        if (problems.Count > 0 || current is null) return Invalid(problems);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var league = await PrepareLeagueAsync(file, current, ct);
        var (teams, pool) = await BuildDraftAsync(file, league, ct);
        await ApplySwapsAsync(file, league, teams, pool, ct);
        var replays = await RecordMatchesAsync(file, league, teams, logs, problems, ct);
        if (problems.Count > 0)
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return Invalid(problems);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await TeamPasteStore.ImportLeagueAsync(db, config, league.Id, ct);
        await PoolSprites.AlignAsync(db, ct);

        log.LogInformation("Imported season {Name} from {Slug}: {Matches} matches, {Replays} from replays",
            league.Name, slug, file.Matches.Count, replays);
        return new(ImportOutcome.Imported, league.Id, league.Name, file.Teams.Count, file.Draft.Picks.Count,
            file.Draft.Skips.Count, file.Swaps.Count, file.Matches.Count, replays);
    }

    public async Task<IReadOnlyList<Importable>> ListAsync(CancellationToken ct)
    {
        var root = Root();
        if (!Directory.Exists(root)) return [];
        var imported = (await db.Leagues.Select(l => l.Name).ToListAsync(ct)).ToHashSet();
        var found = new List<Importable>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var slug = Path.GetFileName(dir);
            var manifest = Path.Combine(dir, ManifestFile);
            if (!SlugPattern.IsMatch(slug) || !File.Exists(manifest)) continue;
            var name = await ReadNameAsync(manifest, ct) ?? slug;
            found.Add(new(slug, name, imported.Contains(name)));
        }
        return found.OrderBy(i => i.Slug, StringComparer.Ordinal).ToList();
    }

    private string Root() => RootFor(config);

    public static string DataRootFor(IConfiguration config) =>
        Path.GetDirectoryName(RootFor(config)) ?? string.Empty;

    public static string RootFor(IConfiguration config)
    {
        var configured = config[RootKey];
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                DefaultRootFolder,
                DefaultRootSubfolder)
            : configured;
    }

    private static async Task<string?> ReadNameAsync(string manifest, CancellationToken ct)
    {
        try
        {
            var file = JsonSerializer.Deserialize<SeasonFile>(await File.ReadAllTextAsync(manifest, ct), JsonOptions);
            return string.IsNullOrWhiteSpace(file?.Name) ? null : file.Name.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ImportResult Invalid(IReadOnlyList<string> problems) =>
        new(ImportOutcome.Invalid, Problems: problems);

    private static bool TryTime(string? text, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out value);

    private static bool TryTier(string? text, out Tier tier)
    {
        var name = Enum.GetNames<Tier>().FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase));
        tier = name is null ? default : Enum.Parse<Tier>(name);
        return name is not null;
    }

    private static bool TryResult(string? text, out MatchResult result)
    {
        result = default;
        var name = Enum.GetNames<MatchResult>()
            .FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (name is null || name == nameof(MatchResult.Pending)) return false;
        result = Enum.Parse<MatchResult>(name);
        return true;
    }

    // ── validation: reads the file only, writes nothing ──────────────────

    private static void Validate(
        SeasonFile file,
        string seasonDir,
        League? current,
        bool playedOnSite,
        List<string> problems,
        Dictionary<int, string> logs)
    {
        ValidateHeader(file, current, playedOnSite, problems);
        ValidateNotHollow(file, problems);
        ValidateTierRules(file, problems);
        var poolNames = ValidatePool(file, problems);
        var teamKeys = ValidateTeams(file, problems);
        var holders = ValidateDraft(file, poolNames, teamKeys, problems);
        ValidateSwaps(file, poolNames, teamKeys, holders, problems);
        ValidateMatches(file, seasonDir, teamKeys, problems, logs);
    }

    private static void ValidateNotHollow(SeasonFile file, List<string> problems)
    {
        if (file.Teams.Count == 0) problems.Add("The season has no teams.");
        if (file.Pool.Count == 0) problems.Add("The season has no pool.");
        if (file.Draft.Picks.Count == 0) problems.Add("The season has no draft picks.");
        if (file.Matches.Count == 0) problems.Add("The season has no matches.");
        if (file.TierRules.Count == 0) problems.Add("The season has no tier rules.");
    }

    private static List<string> Normalise(SeasonFile file)
    {
        var problems = new List<string>();
        file.TierRules = NonNull(file.TierRules, "tierRules: rule", problems);
        file.Pool = NonNull(file.Pool, "pool: entry", problems);
        file.Teams = NonNull(file.Teams, "teams: team", problems);
        file.Swaps = NonNull(file.Swaps, "swaps: swap", problems);
        file.Matches = NonNull(file.Matches, "matches: match", problems);
        file.Draft ??= new DraftFile();
        file.Draft.Slots = NonNull(file.Draft.Slots, "draft.slots: turn", problems);
        file.Draft.Picks = NonNull(file.Draft.Picks, "draft.picks: pick", problems);
        file.Draft.Skips = NonNull(file.Draft.Skips, "draft.skips: skip", problems);
        foreach (var pick in file.Draft.Picks)
            pick.Passed = NonNull(pick.Passed, $"draft.picks: pick #{pick.Number}: passed option", problems);
        foreach (var skip in file.Draft.Skips)
            skip.Passed = NonNull(skip.Passed, $"draft.skips: skip by \"{skip.Team}\" after pick {skip.AfterPick}: passed option", problems);
        return problems;
    }

    private static List<T> NonNull<T>(IReadOnlyList<T?>? items, string label, List<string> problems)
        where T : class
    {
        var kept = new List<T>();
        for (var i = 0; i < (items?.Count ?? 0); i++)
        {
            if (items![i] is { } item) kept.Add(item);
            else problems.Add($"{label} {i + 1} is null.");
        }
        return kept;
    }

    private static void ValidateHeader(SeasonFile file, League? current, bool playedOnSite, List<string> problems)
    {
        var name = file.Name?.Trim();
        if (string.IsNullOrEmpty(name)) problems.Add("The season needs a name.");
        if (current is null)
        {
            problems.Add("There is no current season to take the owner from.");
            return;
        }
        if (name == current.Name) problems.Add($"\"{name}\" is the current season; an import never overwrites it.");
        else if (playedOnSite) problems.Add($"\"{name}\" was played on the site; an import never overwrites it.");
        if (!TryTime(file.StartedAt, out var started))
            problems.Add($"startedAt \"{file.StartedAt}\" is not a valid time.");
        else if (started >= current.CreatedAt)
            problems.Add($"startedAt ({started.ToString(TimeFormat, CultureInfo.InvariantCulture)}) must be earlier than the current season's start ({current.CreatedAt.ToString(TimeFormat, CultureInfo.InvariantCulture)}).");
    }

    private static void ValidateTierRules(SeasonFile file, List<string> problems)
    {
        var seen = new HashSet<Tier>();
        foreach (var rule in file.TierRules)
        {
            if (!TryTier(rule.Tier, out var tier))
                problems.Add($"tierRules: tier \"{rule.Tier}\" is not one of {TierNames}.");
            else if (!seen.Add(tier))
                problems.Add($"tierRules: tier {tier} appears twice.");
        }
    }

    private static HashSet<string> ValidatePool(SeasonFile file, List<string> problems)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < file.Pool.Count; i++)
        {
            var mon = file.Pool[i];
            if (string.IsNullOrWhiteSpace(mon.Name))
            {
                problems.Add($"pool: entry {i + 1} has no name.");
                continue;
            }
            if (!names.Add(mon.Name)) problems.Add($"pool: \"{mon.Name}\" appears twice.");
            if (!TryTier(mon.Tier, out _))
                problems.Add($"pool: \"{mon.Name}\" has tier \"{mon.Tier}\", not one of {TierNames}.");
        }
        return names;
    }

    private static HashSet<string> ValidateTeams(SeasonFile file, List<string> problems)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < file.Teams.Count; i++)
        {
            var team = file.Teams[i];
            if (string.IsNullOrWhiteSpace(team.Key))
            {
                problems.Add($"teams: team {i + 1} has no key.");
                continue;
            }
            if (!keys.Add(team.Key)) problems.Add($"teams: key \"{team.Key}\" appears twice.");
            if (string.IsNullOrWhiteSpace(team.Name)
                || string.IsNullOrWhiteSpace(team.CoachId)
                || string.IsNullOrWhiteSpace(team.CoachName))
                problems.Add($"teams: \"{team.Key}\" needs a name, a coachId and a coachName.");
        }
        return keys;
    }

    private static Dictionary<string, string> ValidateDraft(
        SeasonFile file,
        HashSet<string> poolNames,
        HashSet<string> teamKeys,
        List<string> problems)
    {
        var holders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var firstPick = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var numbers = new HashSet<int>();
        for (var i = 0; i < file.Draft.Slots.Count; i++)
            if (!teamKeys.Contains(file.Draft.Slots[i]))
                problems.Add($"draft.slots: turn {i + 1} names unknown team \"{file.Draft.Slots[i]}\".");

        foreach (var pick in file.Draft.Picks)
        {
            var label = $"draft.picks: pick #{pick.Number}";
            if (!numbers.Add(pick.Number)) problems.Add($"{label} appears twice.");
            if (!teamKeys.Contains(pick.Team)) problems.Add($"{label} names unknown team \"{pick.Team}\".");
            if (!poolNames.Contains(pick.Pokemon ?? ""))
                problems.Add($"{label}: \"{pick.Pokemon}\" is not in the pool.");
            else if (!holders.TryAdd(pick.Pokemon!, pick.Team))
                problems.Add($"{label}: \"{pick.Pokemon}\" is already held by an active pick (#{firstPick[pick.Pokemon!]}).");
            else
                firstPick[pick.Pokemon!] = pick.Number;
            if (pick.Tier is not null && !TryTier(pick.Tier, out _))
                problems.Add($"{label}: tier \"{pick.Tier}\" is not one of {TierNames}.");
            if (!TryTime(pick.MadeAt, out _)) problems.Add($"{label}: madeAt \"{pick.MadeAt}\" is not a valid time.");
            ValidatePassed(pick.Passed, label, poolNames, problems);
        }

        foreach (var skip in file.Draft.Skips)
        {
            var label = $"draft.skips: skip by \"{skip.Team}\" after pick {skip.AfterPick}";
            if (!teamKeys.Contains(skip.Team)) problems.Add($"{label} names unknown team.");
            if (!TryTime(skip.MadeAt, out _)) problems.Add($"{label}: madeAt \"{skip.MadeAt}\" is not a valid time.");
            ValidatePassed(skip.Passed, label, poolNames, problems);
        }
        return holders;
    }

    private static void ValidatePassed(
        List<PassedFile> passed,
        string label,
        HashSet<string> poolNames,
        List<string> problems)
    {
        foreach (var option in passed)
            if (!poolNames.Contains(option.Name ?? ""))
                problems.Add($"{label}: passed option \"{option.Name}\" is not in the pool.");
    }

    private static void ValidateSwaps(
        SeasonFile file,
        HashSet<string> poolNames,
        HashSet<string> teamKeys,
        Dictionary<string, string> holders,
        List<string> problems)
    {
        for (var i = 0; i < file.Swaps.Count; i++)
        {
            var swap = file.Swaps[i];
            var label = $"swaps: swap {i + 1} ({swap.Team}: {swap.Dropped} for {swap.Added})";
            if (!teamKeys.Contains(swap.Team)) problems.Add($"{label} names unknown team.");
            if (!poolNames.Contains(swap.Dropped ?? ""))
                problems.Add($"{label}: dropped \"{swap.Dropped}\" is not in the pool.");
            else if (!holders.TryGetValue(swap.Dropped!, out var dropper) || dropper != swap.Team)
                problems.Add($"{label}: \"{swap.Dropped}\" is not on {swap.Team}'s roster.");
            if (!poolNames.Contains(swap.Added ?? ""))
                problems.Add($"{label}: added \"{swap.Added}\" is not in the pool.");
            else if (holders.TryGetValue(swap.Added!, out var holder) && holder == swap.Team)
                problems.Add($"{label}: {swap.Team} already holds \"{swap.Added}\".");
            if (swap.Tier is not null && !TryTier(swap.Tier, out _))
                problems.Add($"{label}: tier \"{swap.Tier}\" is not one of {TierNames}.");
            if (!TryTime(swap.At, out _)) problems.Add($"{label}: at \"{swap.At}\" is not a valid time.");

            if (swap.Dropped is not null) holders.Remove(swap.Dropped);
            if (swap.Added is not null) holders[swap.Added] = swap.Team;
        }
    }

    private static void ValidateMatches(
        SeasonFile file,
        string seasonDir,
        HashSet<string> teamKeys,
        List<string> problems,
        Dictionary<int, string> logs)
    {
        var folder = Path.GetFullPath(seasonDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var i = 0; i < file.Matches.Count; i++)
        {
            var match = file.Matches[i];
            var label = MatchLabel(i, match);
            if (!teamKeys.Contains(match.Home)) problems.Add($"{label}: unknown home team \"{match.Home}\".");
            if (!teamKeys.Contains(match.Away)) problems.Add($"{label}: unknown away team \"{match.Away}\".");
            if (match.Home == match.Away) problems.Add($"{label}: a team cannot play itself.");
            if (!TryResult(match.Result, out _))
                problems.Add($"{label}: result \"{match.Result}\" is not {ResultNames}.");
            if (!string.IsNullOrWhiteSpace(match.PlayedAt) && !TryTime(match.PlayedAt, out _))
                problems.Add($"{label}: playedAt \"{match.PlayedAt}\" is not a valid time.");
            if (string.IsNullOrWhiteSpace(match.Replay)) continue;

            var full = Path.GetFullPath(Path.Combine(seasonDir, match.Replay));
            if (!full.StartsWith(folder, comparison))
                problems.Add($"{label}: replay \"{match.Replay}\" leaves the season folder.");
            else if (!File.Exists(full))
                problems.Add($"{label}: replay file \"{match.Replay}\" is missing.");
            else if (ReadReplayLog(full) is { } replayLog)
                logs[i] = replayLog;
            else
                problems.Add($"{label}: replay file \"{match.Replay}\" has no battle log.");
        }
    }

    private static string? ReadReplayLog(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("log", out var logProperty)
                && logProperty.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(logProperty.GetString())
                    ? logProperty.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string MatchLabel(int index, MatchFile match) =>
        $"Match {index + 1} ({match.Home} vs {match.Away}, week {match.Week})";

    // ── writing: runs inside the caller's transaction ────────────────────

    private async Task<League> PrepareLeagueAsync(SeasonFile file, League current, CancellationToken ct)
    {
        var name = file.Name!.Trim();
        var existingId = await db.Leagues.Where(l => l.Name == name).Select(l => (int?)l.Id).FirstOrDefaultAsync(ct);
        if (existingId is { } id)
        {
            var draftId = await db.Drafts.Where(d => d.LeagueId == id).Select(d => (int?)d.Id).FirstOrDefaultAsync(ct);
            await ScheduleApi.ResetSeasonAsync(db, id, draftId ?? 0, ct);
            await db.TierRules.Where(r => r.LeagueId == id).ExecuteDeleteAsync(ct);
            await db.Pokemon.Where(p => p.LeagueId == id).ExecuteDeleteAsync(ct);
            db.ChangeTracker.Clear();
        }

        var league = existingId is { } known
            ? await db.Leagues.Include(l => l.Draft).FirstAsync(l => l.Id == known, ct)
            : db.Leagues.Add(new League { Name = name, OwnerId = current.OwnerId }).Entity;
        league.OwnerId = current.OwnerId;
        league.CreatedAt = ParseTime(file.StartedAt);
        league.SeasonWeeks = file.Weeks;
        league.Imported = true;
        league.Draft ??= new Draft();
        await db.SaveChangesAsync(ct);

        foreach (var rule in file.TierRules)
            db.TierRules.Add(new TierRule
            {
                LeagueId = league.Id,
                Tier = Enum.Parse<Tier>(rule.Tier!, true),
                SlotsPerTeam = rule.SlotsPerTeam,
                OptionsOffered = rule.OptionsOffered,
            });
        await db.SaveChangesAsync(ct);
        return league;
    }

    private async Task<(Dictionary<string, Team> Teams, Dictionary<string, PokemonEntry> Pool)> BuildDraftAsync(
        SeasonFile file,
        League league,
        CancellationToken ct)
    {
        var pool = file.Pool.ToDictionary(
            p => p.Name!,
            p => new PokemonEntry
            {
                LeagueId = league.Id,
                Name = p.Name!,
                Tier = Enum.Parse<Tier>(p.Tier!, true),
                DexNumber = p.Dex,
                Sprite = p.Sprite,
                Hp = p.Hp,
                Atk = p.Atk,
                Def = p.Def,
                SpAtk = p.SpAtk,
                SpDef = p.SpDef,
                Speed = p.Speed,
                Type1 = p.Type1,
                Type2 = p.Type2,
                Ability1 = p.Ability1,
                Ability2 = p.Ability2,
                HiddenAbility = p.HiddenAbility,
            },
            StringComparer.OrdinalIgnoreCase);
        db.Pokemon.AddRange(pool.Values);

        var teams = file.Teams.ToDictionary(
            t => t.Key!,
            t => new Team
            {
                LeagueId = league.Id,
                Name = t.Name!,
                CoachId = t.CoachId!,
                CoachName = t.CoachName!,
                PlayoffSeed = t.PlayoffSeed,
                SkipsRemaining = t.SkipsRemaining,
            },
            StringComparer.Ordinal);
        db.Teams.AddRange(teams.Values);
        await db.SaveChangesAsync(ct);

        var draft = league.Draft!;
        draft.State = DraftState.Complete;
        draft.CurrentIndex = file.Draft.Slots.Count;
        DraftEngine.StopClock(draft);
        for (var position = 0; position < file.Draft.Slots.Count; position++)
            db.DraftSlots.Add(new DraftSlot
            {
                DraftId = draft.Id,
                Position = position,
                TeamId = teams[file.Draft.Slots[position]].Id,
                Done = true,
            });

        foreach (var pick in file.Draft.Picks)
        {
            var entry = pool[pick.Pokemon!];
            db.Picks.Add(new Pick
            {
                DraftId = draft.Id,
                PickNumber = pick.Number,
                TeamId = teams[pick.Team].Id,
                PokemonEntryId = entry.Id,
                Tier = pick.Tier is null ? entry.Tier : Enum.Parse<Tier>(pick.Tier, true),
                WasAutoPick = pick.Auto,
                TeraType = pick.TeraType,
                OtherOptions = OptionsJson(pick.Passed, pool),
                MadeAt = ParseTime(pick.MadeAt),
            });
            entry.DraftedByTeamId = teams[pick.Team].Id;
        }

        foreach (var skip in file.Draft.Skips)
            db.DraftSkips.Add(new DraftSkip
            {
                DraftId = draft.Id,
                TeamId = teams[skip.Team].Id,
                AfterPickNumber = skip.AfterPick,
                WasAuto = skip.Auto,
                OtherOptions = OptionsJson(skip.Passed, pool),
                MadeAt = ParseTime(skip.MadeAt),
            });
        await db.SaveChangesAsync(ct);
        return (teams, pool);
    }

    private static string? OptionsJson(List<PassedFile> passed, Dictionary<string, PokemonEntry> pool)
    {
        var options = passed.Select(o =>
        {
            var entry = pool[o.Name!];
            return new
            {
                name = entry.Name,
                sprite = entry.Sprite,
                dexNumber = entry.DexNumber,
                tier = entry.Tier.ToString(),
                teraType = o.TeraType,
            };
        }).ToList();
        return options.Count > 0 ? JsonSerializer.Serialize(options) : null;
    }

    private async Task ApplySwapsAsync(
        SeasonFile file,
        League league,
        Dictionary<string, Team> teams,
        Dictionary<string, PokemonEntry> pool,
        CancellationToken ct)
    {
        if (file.Swaps.Count == 0) return;
        var draftId = league.Draft!.Id;
        var active = await db.Picks
            .Where(p => p.DraftId == draftId && p.ReplacedAt == null)
            .ToDictionaryAsync(p => p.PokemonEntryId, ct);
        var nextNumber = await db.Picks.Where(p => p.DraftId == draftId).MaxAsync(p => p.PickNumber, ct);

        foreach (var swap in file.Swaps)
        {
            var at = ParseTime(swap.At);
            var team = teams[swap.Team];
            var dropped = pool[swap.Dropped!];
            var added = pool[swap.Added!];

            var retired = new List<Pick> { active[dropped.Id] };
            if (active.TryGetValue(added.Id, out var held)) retired.Add(held);
            foreach (var pick in retired)
            {
                pick.ReplacedAt = at;
                active.Remove(pick.PokemonEntryId);
            }
            dropped.DraftedByTeamId = null;
            await db.SaveChangesAsync(ct);

            var created = new Pick
            {
                DraftId = draftId,
                PickNumber = ++nextNumber,
                TeamId = team.Id,
                PokemonEntryId = added.Id,
                Tier = swap.Tier is null ? added.Tier : Enum.Parse<Tier>(swap.Tier, true),
                TeraType = swap.TeraType,
                WasReroll = true,
                MadeAt = at,
            };
            db.Picks.Add(created);
            added.DraftedByTeamId = team.Id;
            await db.SaveChangesAsync(ct);
            active[added.Id] = created;
        }
    }

    private async Task<int> RecordMatchesAsync(
        SeasonFile file,
        League league,
        Dictionary<string, Team> teams,
        Dictionary<int, string> logs,
        List<string> problems,
        CancellationToken ct)
    {
        var created = new List<Match>();
        foreach (var m in file.Matches)
        {
            var match = new Match
            {
                LeagueId = league.Id,
                Week = m.Week,
                PlayoffRound = m.PlayoffRound,
                PlayoffSlot = m.PlayoffSlot,
                HomeTeam = teams[m.Home],
                AwayTeam = teams[m.Away],
                HomeTeamExport = m.HomeExport,
                AwayTeamExport = m.AwayExport,
                Result = MatchResult.Pending,
            };
            db.Matches.Add(match);
            created.Add(match);
        }
        await db.SaveChangesAsync(ct);

        var replays = 0;
        for (var i = 0; i < file.Matches.Count; i++)
        {
            var m = file.Matches[i];
            var match = created[i];
            TryResult(m.Result, out var declared);
            match.ReportedAt = string.IsNullOrWhiteSpace(m.PlayedAt) ? null : ParseTime(m.PlayedAt);

            if (logs.TryGetValue(i, out var replayLog))
            {
                var scored = await scorer.ScoreLogAsync(match, replayLog, ct);
                if (!scored.Ok)
                {
                    problems.Add($"{MatchLabel(i, m)}: {scored.Error}");
                    continue;
                }
                if (scored.Outcome != declared)
                {
                    problems.Add($"{MatchLabel(i, m)}: declared result {declared} but the replay says {scored.Outcome}.");
                    continue;
                }
                match.Result = scored.Outcome;
                match.HomeScore = scored.HomeScore;
                match.AwayScore = scored.AwayScore;
                match.ReplayLog = scored.Log;
                match.ReplayHomeSide = scored.HomeSide;
                match.ReplayUrl = string.Format(CultureInfo.InvariantCulture, ReplayUrlFormat, match.Id);
            }
            else
            {
                match.Result = declared;
                match.HomeScore = m.HomeScore;
                match.AwayScore = m.AwayScore;
            }

            match.HomePlayerId = BlankToNull(m.HomePlayer?.Id);
            match.AwayPlayerId = BlankToNull(m.AwayPlayer?.Id);
            match.HomePlayerName = BlankToNull(m.HomePlayer?.Name);
            match.AwayPlayerName = BlankToNull(m.AwayPlayer?.Name);
            MatchReporting.FillPlayers(match, match.ReplayLog, match.ReplayHomeSide);
            MatchReporting.ApplyToStandings(match, match.Result, +1);
            if (match.ReplayLog is not null && match.ReplayHomeSide is not null)
            {
                await recorder.ApplyAsync(match, match.ReplayHomeSide, match.ReplayLog, match.Result, +1, ct);
                replays++;
            }
            await db.SaveChangesAsync(ct);
        }
        return replays;
    }

    private static string? BlankToNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static DateTimeOffset ParseTime(string? text)
    {
        TryTime(text, out var value);
        return value;
    }

    // ── season.json ──────────────────────────────────────────────────────

    private sealed class SeasonFile
    {
        public string? Name { get; set; }
        public string? StartedAt { get; set; }
        public int Weeks { get; set; }
        public List<TierRuleFile> TierRules { get; set; } = [];
        public List<PoolFile> Pool { get; set; } = [];
        public List<TeamFile> Teams { get; set; } = [];
        public DraftFile Draft { get; set; } = new();
        public List<SwapFile> Swaps { get; set; } = [];
        public List<MatchFile> Matches { get; set; } = [];
    }

    private sealed class TierRuleFile
    {
        public string? Tier { get; set; }
        public int SlotsPerTeam { get; set; }
        public int OptionsOffered { get; set; }
    }

    private sealed class PoolFile
    {
        public string? Name { get; set; }
        public string? Tier { get; set; }
        public int Dex { get; set; }
        public string? Sprite { get; set; }
        public int Hp { get; set; }
        public int Atk { get; set; }
        public int Def { get; set; }
        public int SpAtk { get; set; }
        public int SpDef { get; set; }
        public int Speed { get; set; }
        public string? Type1 { get; set; }
        public string? Type2 { get; set; }
        public string? Ability1 { get; set; }
        public string? Ability2 { get; set; }
        public string? HiddenAbility { get; set; }
    }

    private sealed class TeamFile
    {
        public string? Key { get; set; }
        public string? Name { get; set; }
        public string? CoachId { get; set; }
        public string? CoachName { get; set; }
        public int? PlayoffSeed { get; set; }
        public int SkipsRemaining { get; set; }
    }

    private sealed class DraftFile
    {
        public List<string> Slots { get; set; } = [];
        public List<PickFile> Picks { get; set; } = [];
        public List<SkipFile> Skips { get; set; } = [];
    }

    private sealed class PickFile
    {
        public int Number { get; set; }
        public string Team { get; set; } = "";
        public string? Pokemon { get; set; }
        public string? Tier { get; set; }
        public string? TeraType { get; set; }
        public string? MadeAt { get; set; }
        public bool Auto { get; set; }
        public List<PassedFile> Passed { get; set; } = [];
    }

    private sealed class SkipFile
    {
        public string Team { get; set; } = "";
        public int AfterPick { get; set; }
        public string? MadeAt { get; set; }
        public bool Auto { get; set; }
        public List<PassedFile> Passed { get; set; } = [];
    }

    private sealed class PassedFile
    {
        public string? Name { get; set; }
        public string? TeraType { get; set; }
    }

    private sealed class SwapFile
    {
        public string Team { get; set; } = "";
        public string? Dropped { get; set; }
        public string? Added { get; set; }
        public string? Tier { get; set; }
        public string? TeraType { get; set; }
        public string? At { get; set; }
    }

    private sealed class MatchFile
    {
        public int Week { get; set; }
        public int? PlayoffRound { get; set; }
        public int? PlayoffSlot { get; set; }
        public string Home { get; set; } = "";
        public string Away { get; set; } = "";
        public string? Result { get; set; }
        public int? HomeScore { get; set; }
        public int? AwayScore { get; set; }
        public string? Replay { get; set; }
        public string? PlayedAt { get; set; }
        public PlayerFile? HomePlayer { get; set; }
        public PlayerFile? AwayPlayer { get; set; }
        public string? HomeExport { get; set; }
        public string? AwayExport { get; set; }
    }

    private sealed class PlayerFile
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
    }
}
