namespace DraftLeague.Web.Services;

/// <summary>One stay on the field: from a switch or drag line until the mon leaves or faints.</summary>
internal sealed class IllusionStint
{
    public required int Line { get; init; }
    public required string Side { get; init; }
    public required string Shown { get; init; }
    public required string ShownKey { get; init; }

    /// <summary>Line at which the mon left the field or fainted.</summary>
    public int End { get; set; } = int.MaxValue;

    /// <summary>The species a marker or a |replace| names as the one really here.</summary>
    public string? Known { get; set; }

    /// <summary>It mega evolved or changed forme, which a disguised mon cannot do.</summary>
    public bool Real { get; set; }

    public double EntryHp { get; init; }
    public double EntryMax { get; init; }
    public string EntryStatus { get; init; } = "";
    public double ExitHp { get; set; }
    public double ExitMax { get; set; }
    public string ExitStatus { get; set; } = "";
    public bool Fainted { get; set; }
    public SortedSet<string> Moves { get; } = new(StringComparer.Ordinal);

    /// <summary>It used Mimic, Sketch or Transform, so its moves say nothing about who it is.</summary>
    public bool AnyMoves { get; set; }
}

/// <summary>
/// What a battle log says about who was on the field, read once for
/// <see cref="IllusionResolver"/>: every stint, the Illusion mons each side showed
/// at team preview or on the field, and whether the log can be reasoned about.
/// </summary>
internal sealed class IllusionLog
{
    private const string Fainted = "fnt";
    private const string IdentMark = ": ";
    private const string CalledTag = "[from]";
    private const string ZMoveTag = "[zeffect]";
    private static readonly string[] MaxMovePrefixes = ["Max ", "G-Max "];
    private static readonly HashSet<string> MoveCopiers = ["mimic", "sketch", "transform"];
    private const string Struggle = "struggle";
    private const string RevivalBlessing = "revivalblessing";
    private const string Dynamax = "dynamax";

    /// <summary>The server marked the log: its markers are the whole truth.</summary>
    public bool Verified { get; private set; }

    /// <summary>Dynamax rescales HP on the way out, so HP proves nothing here.</summary>
    public bool Rescaled { get; private set; }

    public List<IllusionStint> Stints { get; } = [];

    /// <summary>side → identity key → species, for the Illusion mons that side is known to hold.</summary>
    public Dictionary<string, Dictionary<string, string>> Illusionists { get; } = [];

    /// <summary>Sides whose whole roster is listed at team preview.</summary>
    public HashSet<string> Previewed { get; } = [];

    /// <summary>Sides that used Revival Blessing, where a fainted mon can come back.</summary>
    public HashSet<string> Revived { get; } = [];

    public static IllusionLog Read(string[] lines)
    {
        var log = new IllusionLog();
        var active = new Dictionary<string, IllusionStint>();
        var zPowered = new HashSet<string>();

        for (var at = 0; at < lines.Length; at++)
        {
            var line = lines[at].TrimEnd('\r');
            if (line.Length == 0 || line[0] != '|') continue;
            var parts = line.Split('|');
            var slot = parts.Length > 2 ? ReplayStatsScraper.SlotId(parts[2]) : "";
            active.TryGetValue(slot, out var stint);

            switch (parts[1])
            {
                case IllusionResolver.Marker:
                    if (parts.Length < 4 || parts[3].Length == 0) log.Verified = true;
                    else if (stint is not null) log.Reveal(stint, parts[3]);
                    break;

                case "poke" when parts.Length > 3:
                    log.Previewed.Add(parts[2]);
                    log.NoteIllusionist(parts[2], SpeciesOf(parts[3]));
                    break;

                case "switch" or "drag" when parts.Length > 4:
                {
                    if (stint is not null && stint.End == int.MaxValue) stint.End = at;
                    var (hp, max, status) = ParseCondition(parts[4], 0);
                    var shown = SpeciesOf(parts[3]);
                    var entered = new IllusionStint
                    {
                        Line = at, Side = slot[..2], Shown = shown, ShownKey = KeyOf(parts[2], shown),
                        EntryHp = hp, EntryMax = max, EntryStatus = status,
                        ExitHp = hp, ExitMax = max, ExitStatus = status,
                    };
                    active[slot] = entered;
                    log.Stints.Add(entered);
                    log.NoteIllusionist(entered.Side, shown);
                    zPowered.Remove(slot);
                    break;
                }

                case "replace" when parts.Length > 3 && stint is not null:
                    log.Reveal(stint, SpeciesOf(parts[3]));
                    break;

                case "swap" when slot.Length >= 2:
                {
                    string first = slot[..2] + "a", second = slot[..2] + "b";
                    active.TryGetValue(first, out var a);
                    active.TryGetValue(second, out var b);
                    if (b is null) active.Remove(first); else active[first] = b;
                    if (a is null) active.Remove(second); else active[second] = a;
                    break;
                }

                case "faint" when stint is not null:
                    stint.Fainted = true;
                    stint.ExitHp = 0;
                    if (stint.End == int.MaxValue) stint.End = at;
                    break;

                case "-damage" or "-heal" or "-sethp" when parts.Length > 3:
                    for (var i = 2; i + 1 < parts.Length; i += 2)
                    {
                        if (!active.TryGetValue(ReplayStatsScraper.SlotId(parts[i]), out var hit)) break;
                        (hit.ExitHp, hit.ExitMax, hit.ExitStatus) = ParseCondition(parts[i + 1], hit.ExitMax);
                    }
                    break;

                case "-status" when parts.Length > 3 && stint is not null:
                    stint.ExitStatus = parts[3].Trim();
                    break;

                case "-curestatus" when stint is not null:
                    stint.ExitStatus = "";
                    break;

                case "-mega" or "detailschange" or "-formechange" when stint is not null:
                    stint.Real = true;
                    break;

                case "-transform" when stint is not null:
                    stint.AnyMoves = true;
                    break;

                case "-zpower":
                    zPowered.Add(slot);
                    break;

                case "-start" when parts.Length > 3 && ReplayStatsScraper.ToId(parts[3]) == Dynamax:
                    log.Rescaled = true;
                    break;

                case "move" when parts.Length > 3 && stint is not null:
                {
                    var id = ReplayStatsScraper.ToId(parts[3]);
                    if (id == RevivalBlessing) log.Revived.Add(stint.Side);
                    if (MoveCopiers.Contains(id)) stint.AnyMoves = true;
                    var ownMove = !zPowered.Remove(slot)
                        && id != Struggle
                        && !MaxMovePrefixes.Any(parts[3].StartsWith)
                        && !parts.Skip(4).Any(tag => tag.StartsWith(CalledTag) || tag.StartsWith(ZMoveTag));
                    if (ownMove) stint.Moves.Add(id);
                    break;
                }
            }
        }
        return log;
    }

    /// <summary>
    /// Who a stint claims to be. An Illusion mon is keyed by its species, the only thing a
    /// team preview or a |replace| gives; any other mon by nickname and base species, which
    /// stay put through a mega or forme change.
    /// </summary>
    public static string KeyOf(string ident, string species)
    {
        if (IllusionResolver.HasIllusion(species)) return ReplayStatsScraper.ToId(species);
        var mark = ident.IndexOf(IdentMark, StringComparison.Ordinal);
        var nickname = mark >= 0 ? ident[(mark + IdentMark.Length)..] : ident;
        return nickname + "|" + ReplayStatsScraper.ToId(species.Split('-')[0]);
    }

    private static string SpeciesOf(string details) => details.Split(',')[0].Trim();

    private void Reveal(IllusionStint stint, string details)
    {
        stint.Known = SpeciesOf(details);
        NoteIllusionist(stint.Side, stint.Known);
    }

    private void NoteIllusionist(string side, string species)
    {
        if (!IllusionResolver.HasIllusion(species)) return;
        if (!Illusionists.TryGetValue(side, out var held)) Illusionists[side] = held = [];
        held[ReplayStatsScraper.ToId(species)] = species;
    }

    /// <summary>"146/166 psn" | "88/100" | "0 fnt" → current HP, max HP and status.</summary>
    private static (double Hp, double Max, string Status) ParseCondition(string condition, double knownMax)
    {
        var tokens = condition.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var status = tokens.Length > 1 ? tokens[1] : "";
        var slash = tokens.Length > 0 ? tokens[0].IndexOf('/') : -1;
        if (slash < 0 || status == Fainted) return (0, knownMax, "");
        return double.TryParse(tokens[0][..slash], out var hp) && double.TryParse(tokens[0][(slash + 1)..], out var max)
            ? (hp, max, status)
            : (0, knownMax, status);
    }
}
