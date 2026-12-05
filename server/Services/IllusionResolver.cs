namespace DraftLeague.Web.Services;

/// <summary>
/// Works out which switch-ins were really a mon disguised by Illusion (Zorua and
/// Zoroark, both regions), so the scraper credits the real mon for the whole stay.
///
/// In order of authority:
/// 1. Our own battle server replays each finished battle and marks the log
///    (<see cref="Marker"/>): a bare marker line says the identities are verified,
///    and a marker after a switch or drag names the mon really entering.
/// 2. A |replace| is the game itself revealing the mon, which was there since its
///    switch-in.
/// 3. Otherwise the log is searched for the only story that fits. Each stay is
///    either the mon shown or one of the side's Illusion mons, and a mon cannot be
///    on the field twice, come back after fainting, change HP or gain a status on
///    the bench (Regenerator and status cures aside), first enter hurt, or use
///    more than four moves. A stay is given to the Illusion mon only when no
///    story fits without it and one fits with it.
///
/// Step 3 needs the side's team preview and never guesses: a disguise that left
/// no contradiction in the log stays credited to the mon shown. It reads no
/// learnsets, types or abilities.
/// </summary>
public static class IllusionResolver
{
    public const string Marker = "zstillusion";

    private const string MarkerLine = "|" + Marker + "|";
    private const int MoveSlots = 4;
    private const double RegeneratorShare = 1.0 / 3;
    private const double HpTolerance = 0.011;
    private const int SearchBudget = 20000;
    private static readonly string[] IllusionFamilies = ["Zorua", "Zoroark"];

    public static bool HasIllusion(string species) =>
        IllusionFamilies.Any(family => species == family || species.StartsWith(family + "-", StringComparison.Ordinal));

    /// <summary>The log without our marker lines, as the game itself wrote it.</summary>
    public static string StripMarkers(string log) =>
        log.Contains(MarkerLine, StringComparison.Ordinal)
            ? string.Join('\n', log.Split('\n').Where(line => !line.StartsWith(MarkerLine, StringComparison.Ordinal)))
            : log;

    /// <summary>Line index of each switch or drag that was a disguise → the species really entering.</summary>
    public static Dictionary<int, string> DisguisedEntries(string[] lines)
    {
        var found = new Dictionary<int, string>();
        if (!lines.Any(line => IllusionFamilies.Any(family => line.Contains(family, StringComparison.Ordinal)))) return found;

        var log = IllusionLog.Read(lines);
        foreach (var stint in log.Stints)
            if (stint.Known is not null && stint.Known != stint.Shown)
                found[stint.Line] = stint.Known;
        if (log.Verified || log.Rescaled) return found;

        foreach (var (side, illusionists) in log.Illusionists)
        {
            if (!log.Previewed.Contains(side) || log.Revived.Contains(side)) continue;
            var search = new Search(log.Stints.Where(stint => stint.Side == side).ToList(), illusionists.Keys.ToList());
            foreach (var (stint, key) in search.Disguises())
                found[stint.Line] = illusionists[key];
        }
        return found;
    }

    private readonly record struct Seen(IllusionStint Last, bool Fainted, string Moves, bool AnyMoves);

    private enum Verdict { No, Yes, Unknown }

    /// <summary>The stories that fit one side's stints, searched depth first in battle order.</summary>
    private sealed class Search(List<IllusionStint> stints, List<string> illusionists)
    {
        private const char MoveSeparator = ',';

        private readonly SortedDictionary<string, Seen> seen = new(StringComparer.Ordinal);
        private readonly HashSet<string> deadEnds = [];
        private int budget;
        private int pinnedAt;
        private string? pinnedKey;

        public IEnumerable<(IllusionStint Stint, string Key)> Disguises()
        {
            for (var at = 0; at < stints.Count; at++)
            {
                var stint = stints[at];
                if (Choices(at).Count < 2 || Fits(at, stint.ShownKey) != Verdict.No) continue;
                var others = Choices(at).Where(key => key != stint.ShownKey).Select(key => (key, verdict: Fits(at, key))).ToList();
                if (others.Count(o => o.verdict == Verdict.Yes) == 1 && others.All(o => o.verdict != Verdict.Unknown))
                    yield return (stint, others.First(o => o.verdict == Verdict.Yes).key);
            }
        }

        private List<string> Choices(int at)
        {
            var stint = stints[at];
            if (stint.Known is not null) return [IllusionLog.KeyOf("", stint.Known)];
            if (stint.Real) return [stint.ShownKey];
            return [stint.ShownKey, .. illusionists.Where(key => key != stint.ShownKey)];
        }

        /// <summary>Whether any story has the stint at <paramref name="at"/> be <paramref name="key"/>.</summary>
        private Verdict Fits(int at, string key)
        {
            seen.Clear();
            deadEnds.Clear();
            budget = SearchBudget;
            (pinnedAt, pinnedKey) = (at, key);
            if (Walk(0)) return Verdict.Yes;
            return budget < 0 ? Verdict.Unknown : Verdict.No;
        }

        private bool Walk(int at)
        {
            if (at == stints.Count) return true;
            if (--budget < 0) return false;
            var state = at + ":" + string.Join(';', seen.Select(s => $"{s.Key}={s.Value.Last.Line},{s.Value.Fainted},{s.Value.AnyMoves},{s.Value.Moves}"));
            if (deadEnds.Contains(state)) return false;

            foreach (var key in at == pinnedAt ? new List<string> { pinnedKey! } : Choices(at))
            {
                var had = seen.TryGetValue(key, out var before);
                if (!Enter(stints[at], key, had ? before : (Seen?)null)) continue;
                if (Walk(at + 1)) return true;
                if (had) seen[key] = before; else seen.Remove(key);
            }
            if (budget >= 0) deadEnds.Add(state);
            return false;
        }

        /// <summary>Records <paramref name="key"/> entering as this stint, unless that breaks a rule.</summary>
        private bool Enter(IllusionStint stint, string key, Seen? before)
        {
            var moves = stint.Moves;
            var anyMoves = stint.AnyMoves;
            if (before is { } earlier)
            {
                var last = earlier.Last;
                if (earlier.Fainted || last.End > stint.Line) return false;
                if (stint.EntryStatus.Length > 0 && stint.EntryStatus != last.ExitStatus) return false;
                if (stint.EntryMax != last.ExitMax) return false;
                var gained = (stint.EntryHp - last.ExitHp) / stint.EntryMax;
                if (gained < -HpTolerance || gained > RegeneratorShare + HpTolerance) return false;
                anyMoves |= earlier.AnyMoves;
                if (earlier.Moves.Length > 0)
                    moves = new SortedSet<string>(moves.Concat(earlier.Moves.Split(MoveSeparator)), StringComparer.Ordinal);
            }
            else if (stint.EntryHp != stint.EntryMax || stint.EntryStatus.Length > 0)
                return false;

            if (!anyMoves && moves.Count > MoveSlots) return false;
            seen[key] = new Seen(stint, stint.Fainted, string.Join(MoveSeparator, moves), anyMoves);
            return true;
        }
    }
}
