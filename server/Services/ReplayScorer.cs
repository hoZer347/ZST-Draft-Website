using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Turns a Pokémon Showdown replay URL into a scored result for a match.
///
/// The replay log names the two Showdown accounts, but those aren't our coach
/// names, so we don't trust them to say who won which side. Instead we read the
/// species each side brought and match them against the two teams' drafted
/// rosters: the side whose mons are a team's mons *is* that team. The winner line
/// then tells us which side won, and the faint count gives the mons-remaining
/// score.
/// </summary>
public class ReplayScorer(AppDbContext db, HttpClient http, ILogger<ReplayScorer> logger)
{
    public record Result(
        bool Ok,
        string? Error = null,
        MatchResult Outcome = MatchResult.Pending,
        int HomeScore = 0,
        int AwayScore = 0,
        // On success, the raw battle log and which Showdown side ("p1"/"p2")
        // played the home team, everything the stats recorder needs to attribute
        // per-mon stats without fetching or re-parsing the replay again.
        string? Log = null,
        string? HomeSide = null);

    /// <summary>
    /// Fetches and scores <paramref name="replayUrl"/> against the two teams in
    /// <paramref name="match"/>. Read-only: the caller persists the returned score.
    /// </summary>
    public async Task<Result> ScoreAsync(Match match, string replayUrl, CancellationToken ct = default)
    {
        var (ok, log, error) = await FetchLogAsync(replayUrl, ct);
        if (!ok) return new(false, error);
        return await ScoreLogAsync(match, log, ct);
    }

    /// <summary>
    /// Auto-attributes a pasted pokemonshowdown.com replay to a scheduled match,
    /// the URL equivalent of <see cref="ReportAsync"/>. For coaches who play their
    /// game on the official Showdown server and submit the replay link afterwards.
    /// </summary>
    public async Task<AutoReport> ReportFromUrlAsync(string replayUrl, CancellationToken ct = default)
    {
        var (ok, log, error) = await FetchLogAsync(replayUrl, ct);
        if (!ok) return new(false, error);
        return await ReportAsync(log, ct);
    }

    /// <summary>Normalises a replay URL and pulls the battle log out of its JSON.</summary>
    private async Task<(bool Ok, string Log, string? Error)> FetchLogAsync(string replayUrl, CancellationToken ct)
    {
        if (!TryNormalize(replayUrl, out var jsonUrl))
            return (false, "", "That doesn't look like a pokemonshowdown.com replay link.");
        try
        {
            var body = await http.GetStringAsync(jsonUrl, ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("log", out var logProp))
                return (false, "", "The replay had no battle log.");
            return (true, logProp.GetString() ?? "", null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not fetch replay {Url}", jsonUrl);
            return (false, "", "Couldn't fetch that replay, check the link and try again.");
        }
    }

    /// <summary>
    /// Scores an already-in-hand battle log against the two teams in
    /// <paramref name="match"/>, same logic as <see cref="ScoreAsync"/> minus the
    /// fetch. Used when the log comes straight off our own Showdown server (the
    /// auto-report path) rather than a pasted replay URL.
    /// </summary>
    public async Task<Result> ScoreLogAsync(Match match, string log, CancellationToken ct = default)
    {
        var parsed = ParseLog(log);
        if (IsPracticeFormat(parsed))
            return new(false, "Scrims and Random ZST are practice games, so they aren't recorded as league results.");
        if (parsed.Winner is null && !parsed.Tie)
            return new(false, "The replay doesn't look finished, no winner is recorded.");

        var assignment = await AssignSidesAsync(match, parsed, ct);
        if (assignment.Error is not null) return new(false, assignment.Error);
        var homeSide = assignment.HomeSide!;
        var awaySide = homeSide == "p1" ? "p2" : "p1";

        // Survivors = roster size (from |teamsize|) minus faints. Uses the true mon
        // count, NOT the de-duped Brought set, so a mon shown under two names (a forme
        // hidden in team preview, e.g. Urshifu-Rapid-Strike) never inflates the score.
        var homeScore = Math.Max(0, SideSize(parsed, homeSide) - parsed.Faints.GetValueOrDefault(homeSide));
        var awayScore = Math.Max(0, SideSize(parsed, awaySide) - parsed.Faints.GetValueOrDefault(awaySide));

        if (parsed.Tie)
            return new(true, Outcome: MatchResult.Draw, HomeScore: homeScore, AwayScore: awayScore,
                Log: log, HomeSide: homeSide);

        // Winner line carries a Showdown username; resolve it to a side, then to
        // home/away via the assignment we just chose.
        var winnerSide = parsed.Players.FirstOrDefault(kv =>
            string.Equals(kv.Value, parsed.Winner, StringComparison.OrdinalIgnoreCase)).Key;
        if (winnerSide is null)
            return new(false, "Couldn't tell which side won from the replay.");

        var outcome = winnerSide == homeSide ? MatchResult.HomeWin : MatchResult.AwayWin;
        return new(true, Outcome: outcome, HomeScore: homeScore, AwayScore: awayScore,
            Log: log, HomeSide: homeSide);
    }

    private sealed record SideAssignment(string? HomeSide, string? Error = null);

    /// <summary>
    /// Which Showdown side ("p1"/"p2") played the home team, by trying both side to team
    /// assignments against the two rosters and keeping whichever fits best. An
    /// assignment only counts when each side's team drafted a clear majority of that
    /// side's mons, so a stray battle sharing a couple of mons never passes.
    /// </summary>
    private async Task<SideAssignment> AssignSidesAsync(Match match, Parsed parsed, CancellationToken ct)
    {
        // Each team's drafted roster keyed by name and sprite slug, resolved the way the
        // stats scraper credits mons: a mega shown as its base or a form that shares its
        // draft entry (Keldeo-Resolute) counts toward the pick it belongs to.
        var maps = ReplayStatsScraper.PickMaps(await db.Picks
            .Include(p => p.PokemonEntry)
            .Where(p => p.TeamId == match.HomeTeamId || p.TeamId == match.AwayTeamId)
            .ToListAsync(ct));
        if (!maps.TryGetValue(match.HomeTeamId, out var homeMap) || !maps.TryGetValue(match.AwayTeamId, out var awayMap))
            return new(null, "Both teams need a drafted roster before a replay can be scored.");

        var p1 = parsed.Brought.GetValueOrDefault("p1") ?? [];
        var p2 = parsed.Brought.GetValueOrDefault("p2") ?? [];

        var size1 = SideSize(parsed, "p1");
        var size2 = SideSize(parsed, "p2");
        var straightHome = ReplayStatsScraper.CountOwned(homeMap, p1);
        var straightAway = ReplayStatsScraper.CountOwned(awayMap, p2);
        var swappedAway = ReplayStatsScraper.CountOwned(awayMap, p1);
        var swappedHome = ReplayStatsScraper.CountOwned(homeMap, p2);
        var straight = IsMajority(straightHome, size1) && IsMajority(straightAway, size2)
            ? straightHome + straightAway : 0; // p1=home
        var swapped = IsMajority(swappedAway, size1) && IsMajority(swappedHome, size2)
            ? swappedAway + swappedHome : 0;   // p1=away
        if (straight == 0 && swapped == 0)
            return new(null, "Couldn't match the replay's teams to this matchup, is it the right battle?");

        return new(straight >= swapped ? "p1" : "p2");
    }

    /// <summary>The pending match a battle log belongs to, plus its score, or why not.</summary>
    public record AutoReport(
        bool Ok, string? Reason = null, int MatchId = 0,
        MatchResult Outcome = MatchResult.Pending, int HomeScore = 0, int AwayScore = 0,
        string? HomeSide = null, string? Log = null);

    /// <summary>
    /// Given a finished battle's log (from our own Showdown server), works out which
    /// scheduled match it is by mapping each side's revealed species to the team that
    /// drafted them, then finds the pending match between those two teams, or the
    /// latest recorded one as a redo, and scores it. Returns Ok=false (with a reason)
    /// for anything that isn't a league game, scrims, teambuilder test battles, etc.,
    /// so the caller can ignore it quietly.
    /// </summary>
    public async Task<AutoReport> ReportAsync(string log, CancellationToken ct = default)
    {
        var parsed = ParseLog(log);
        if (parsed.Winner is null && !parsed.Tie) return new(false, "no winner recorded");

        var matchup = await FindMatchupAsync(parsed, ct);
        if (matchup.Between is null) return new(false, matchup.Reason);

        // These two teams may be scheduled against each other more than once (a
        // double round-robin, or a longer season that wraps). Prefer the most recent
        // still-pending matchup. If every scheduled game between them is already
        // recorded, fall back to the most recent recorded one and treat this battle as
        // a REDO of it: the caller (RecordReportAsync) backs the old result out and
        // replaces it, so a game re-played on our server refreshes the result, the
        // per-mon stats and the stored team builds.
        var match = await matchup.Between.FirstOrDefaultAsync(m => m.Result == MatchResult.Pending, ct)
                    ?? await matchup.Between.FirstOrDefaultAsync(ct);
        if (match is null) return new(false, "no scheduled match between these teams");
        if (await Playoffs.IsLockedAsync(db, match, ct)) return new(false, Playoffs.LockedError);

        var score = await ScoreLogAsync(match, log, ct);
        if (!score.Ok) return new(false, score.Error);
        return new(true, MatchId: match.Id, Outcome: score.Outcome, HomeScore: score.HomeScore,
            AwayScore: score.AwayScore, HomeSide: score.HomeSide, Log: score.Log);
    }

    private sealed record Matchup(IOrderedQueryable<Match>? Between, string? Reason = null);

    /// <summary>
    /// Maps each side's revealed species to the current-season team that drafted them
    /// and returns the matches scheduled between those two teams, newest first.
    /// </summary>
    private async Task<Matchup> FindMatchupAsync(Parsed parsed, CancellationToken ct)
    {
        var p1 = parsed.Brought.GetValueOrDefault("p1") ?? [];
        var p2 = parsed.Brought.GetValueOrDefault("p2") ?? [];
        if (p1.Count == 0 || p2.Count == 0) return new(null, "no mons revealed");

        // species id -> the mon drafted this season. Each mon belongs to exactly one
        // team, so a side's mons resolve to a single owner: that coach's team. Exact ids
        // win over base ids, so a drafted mega and its drafted base stay apart.
        var drafted = await Seasons.CurrentPool(db)
            .Where(p => p.DraftedByTeamId != null)
            .Select(p => new Drafted(p.Id, p.Name, p.Sprite, p.DraftedByTeamId!.Value))
            .ToListAsync(ct);
        var owner = new Dictionary<string, Drafted>();
        foreach (var d in drafted)
        {
            owner[ToId(d.Name)] = d;
            if (!string.IsNullOrEmpty(d.Sprite)) owner[ToId(d.Sprite)] = d;
        }
        foreach (var d in drafted)
        {
            owner.TryAdd(ReplayStatsScraper.BaseId(d.Name), d);
            if (!string.IsNullOrEmpty(d.Sprite)) owner.TryAdd(ReplayStatsScraper.BaseId(d.Sprite), d);
        }
        owner.Remove("");

        int? TeamOf(HashSet<string> mons, int size)
        {
            var tally = mons.Select(m => ReplayStatsScraper.ResolveInMap(owner, m)).OfType<Drafted>().Distinct()
                .GroupBy(d => d.TeamId).ToDictionary(g => g.Key, g => g.Count());
            if (tally.Count == 0) return null;
            var best = tally.OrderByDescending(kv => kv.Value).First();
            return IsMajority(best.Value, size) ? best.Key : null;
        }

        var t1 = TeamOf(p1, SideSize(parsed, "p1"));
        var t2 = TeamOf(p2, SideSize(parsed, "p2"));
        if (t1 is null || t2 is null || t1 == t2)
            return new(null, "couldn't map both sides to distinct drafted teams");

        var between = db.Matches
            .Include(m => m.HomeTeam).Include(m => m.AwayTeam)
            .Where(m => (m.HomeTeamId == t1 && m.AwayTeamId == t2) || (m.HomeTeamId == t2 && m.AwayTeamId == t1))
            .OrderByDescending(m => m.Week).ThenByDescending(m => m.ScheduledFor).ThenByDescending(m => m.Id);
        return new(between);
    }

    /// <summary>A started battle's official match, or why it isn't one.</summary>
    public record StartedMatch(bool Ok, string? Reason = null, int MatchId = 0);

    /// <summary>
    /// Given the log of a battle that has just started on our Showdown server, works
    /// out whether it is the pending official match between two drafted teams, using
    /// the same recognition as <see cref="ReportAsync"/>. Never matches a practice
    /// format, a finished battle or a redo of a recorded match.
    /// </summary>
    public async Task<StartedMatch> FindStartedAsync(string log, CancellationToken ct = default)
    {
        var parsed = ParseLog(log);
        if (IsPracticeFormat(parsed)) return new(false, "practice format");
        if (parsed.Winner is not null || parsed.Tie) return new(false, "battle already finished");

        var matchup = await FindMatchupAsync(parsed, ct);
        if (matchup.Between is null) return new(false, matchup.Reason);

        var match = await matchup.Between.FirstOrDefaultAsync(m => m.Result == MatchResult.Pending, ct);
        if (match is null) return new(false, "no pending match between these teams");
        if (await Playoffs.IsLockedAsync(db, match, ct)) return new(false, Playoffs.LockedError);

        var assignment = await AssignSidesAsync(match, parsed, ct);
        if (assignment.Error is not null) return new(false, assignment.Error);
        return new(true, MatchId: match.Id);
    }

    /// <summary>A side's real mon count: |teamsize|, else the de-duped Brought count.</summary>
    private static int SideSize(Parsed parsed, string side) =>
        parsed.Sizes.GetValueOrDefault(side, parsed.Brought.GetValueOrDefault(side)?.Count ?? 0);

    private static bool IsMajority(int owned, int size) => size > 0 && owned * 2 > size;

    private sealed record Drafted(int Id, string Name, string? Sprite, int TeamId);

    /// <summary>How many mons each Showdown side ("p1"/"p2") lost in a stored battle log.</summary>
    public static Dictionary<string, int> FaintsBySide(string log) => ParseLog(log).Faints;

    /// <summary>The Showdown name of each side ("p1"/"p2") in a stored battle log.</summary>
    public static Dictionary<string, string> PlayersBySide(string log) =>
        new(ParseLog(log).Players);

    private static readonly string[] PracticeFormats = ["scrims", "random zst"];

    /// <summary>Whether a battle log is a practice game (Scrims or Random ZST), which is never a league result.</summary>
    public static bool IsPracticeFormat(string log) => IsPracticeFormat(ParseLog(log));

    private static bool IsPracticeFormat(Parsed parsed) =>
        parsed.Format is not null
        && PracticeFormats.Any(f => parsed.Format.Contains(f, StringComparison.OrdinalIgnoreCase));

    // ── log parsing ──────────────────────────────────────────────────────

    private record Parsed(
        // The |tier| line's format name, e.g. "[Gen 9 Champions] NatDex Scrims".
        string? Format,
        string? Winner,
        bool Tie,
        Dictionary<string, string> Players,
        Dictionary<string, HashSet<string>> Brought,
        Dictionary<string, int> Faints,
        // Mons per side (its roster size), for scoring. From |teamsize|, falling back
        // to the |poke| count. NOT the Brought set's size: that de-dups by species and
        // double-counts a mon whose team-preview name differs from its battle forme
        // (Urshifu vs Urshifu-Rapid-Strike), which would inflate the survivor score.
        Dictionary<string, int> Sizes);

    /// <summary>
    /// Walks the pipe-delimited battle log. Collects the format, the two players, the
    /// species each side revealed (team-preview <c>|poke|</c> plus any
    /// <c>|switch|/|drag|</c>), each side's faint count, and the winner.
    /// </summary>
    private static Parsed ParseLog(string log)
    {
        var players = new Dictionary<string, string>();
        var brought = new Dictionary<string, HashSet<string>>();
        var faints = new Dictionary<string, int>();
        var sizes = new Dictionary<string, int>();     // |teamsize| (authoritative roster count)
        var pokeCount = new Dictionary<string, int>(); // |poke| line count, a fallback
        string? format = null;
        string? winner = null;
        var tie = false;

        HashSet<string> Side(string s) =>
            brought.TryGetValue(s, out var set) ? set : brought[s] = new(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in log.Split('\n'))
        {
            if (raw.Length == 0 || raw[0] != '|') continue;
            var parts = raw.Split('|'); // parts[0] is the empty piece before the first '|'
            if (parts.Length < 2) continue;

            switch (parts[1])
            {
                case "player" when parts.Length >= 4 && parts[3].Length > 0:
                    players[parts[2]] = parts[3];
                    break;

                case "teamsize" when parts.Length >= 4 && int.TryParse(parts[3], out var ts):
                    sizes[parts[2]] = ts;
                    break;

                case "poke" when parts.Length >= 4:
                    Side(parts[2]).Add(Species(parts[3]));
                    pokeCount[parts[2]] = pokeCount.GetValueOrDefault(parts[2]) + 1;
                    break;

                case "switch" or "drag" when parts.Length >= 4:
                    // parts[2] is "p1a: Nickname"; the side is its first two chars.
                    Side(parts[2][..2]).Add(Species(parts[3]));
                    break;

                case "faint" when parts.Length >= 3 && parts[2].Length >= 2:
                    var side = parts[2][..2];
                    faints[side] = faints.GetValueOrDefault(side) + 1;
                    break;

                case "tier" when parts.Length >= 3:
                    format = parts[2].Trim();
                    break;

                case "win" when parts.Length >= 3:
                    winner = parts[2].Trim();
                    break;

                case "tie":
                    tie = true;
                    break;
            }
        }

        // Prefer the explicit |teamsize|; fall back to the |poke| count where a log
        // somehow lacked it.
        foreach (var (side, n) in pokeCount)
            if (!sizes.ContainsKey(side)) sizes[side] = n;

        return new Parsed(format, winner, tie, players, brought, faints, sizes);
    }

    /// <summary>Species out of a "Charizard-Mega-Y, L50, M" detail string.</summary>
    private static string Species(string detail) => detail.Split(',')[0].Trim();

    /// <summary>Showdown's toID: lowercase, alphanumerics only. "Great Tusk" -> "greattusk".</summary>
    private static string ToId(string s)
    {
        Span<char> buf = stackalloc char[s.Length];
        var n = 0;
        foreach (var c in s)
            if (char.IsLetterOrDigit(c)) buf[n++] = char.ToLowerInvariant(c);
        return new string(buf[..n]);
    }

    /// <summary>
    /// Accepts any replay.pokemonshowdown.com link and yields its <c>.json</c>
    /// form. Host-locked so a submitted URL can't point our fetch at something else.
    /// </summary>
    private static bool TryNormalize(string raw, out string jsonUrl)
    {
        jsonUrl = "";
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (!uri.Host.Equals("replay.pokemonshowdown.com", StringComparison.OrdinalIgnoreCase)) return false;

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length <= 1) return false; // no battle id
        if (path.EndsWith(".log")) path = path[..^4];
        if (!path.EndsWith(".json")) path += ".json";
        jsonUrl = $"https://{uri.Host}{path}";
        return true;
    }
}
