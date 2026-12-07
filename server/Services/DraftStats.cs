using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Analytics over one or more seasons' drafts: which mons were snapped up the instant they
/// were offered, which were passed over the most, and how Tera types fared among
/// chosen picks vs rejected options, plus each coach's time on the clock (<see cref="DraftSpeed"/>).
/// Everything is derived from the picks + skips, their times and their OtherOptions
/// snapshots, the options offered but not taken each turn, so nothing here is stored
/// separately; it's a read-only view over the draft. Only skips that
/// <see cref="DraftSkip.CountsAsRejection"/> add rejections; every skip is still a turn
/// on the clock.
/// Positions compare by season (oldest first) and then by place in that season's draft.
/// </summary>
public static class DraftStats
{
    private const int MaxListed = 15;

    private sealed record Option(string? Name, string? Sprite, int DexNumber, string? Tier, string? TeraType);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly record struct Position(int Season, int Place) : IComparable<Position>
    {
        public int CompareTo(Position other) =>
            Season != other.Season ? Season.CompareTo(other.Season) : Place.CompareTo(other.Place);
    }

    public static async Task<bool> HasDraftAsync(AppDbContext db, int leagueId, CancellationToken ct = default) =>
        await db.Drafts.AnyAsync(d => d.LeagueId == leagueId, ct);

    public static async Task<object> ComputeAsync(
        AppDbContext db,
        IReadOnlyList<int> leagueIds,
        string? myId,
        CancellationToken ct = default)
    {
        var withDraft = (await db.Drafts
                .Where(d => leagueIds.Contains(d.LeagueId))
                .Select(d => d.LeagueId)
                .ToListAsync(ct))
            .ToHashSet();

        var newestFirst = await Seasons.IdsNewestFirst(db).ToListAsync(ct);
        var seasonRank = newestFirst
            .Select((id, i) => (id, rank: newestFirst.Count - 1 - i))
            .ToDictionary(x => x.id, x => x.rank);
        int RankOf(int leagueId) => seasonRank.GetValueOrDefault(leagueId);

        var picks = (await db.Picks
                .Where(p => withDraft.Contains(p.Draft.LeagueId) && !p.WasReroll)
                .Select(p => new
                {
                    p.Draft.LeagueId,
                    p.PickNumber,
                    p.PokemonEntry.Name,
                    p.PokemonEntry.Sprite,
                    p.PokemonEntry.DexNumber,
                    Tier = p.PokemonEntry.Tier.ToString(),
                    p.TeraType,
                    p.OtherOptions,
                    Trainer = p.Team.CoachName,
                    p.Team.CoachId,
                })
                .ToListAsync(ct))
            .Select(p => (Pos: new Position(RankOf(p.LeagueId), p.PickNumber), P: p))
            .OrderBy(x => x.Pos)
            .ToList();
        var skips = (await db.DraftSkips
                .Where(DraftSkip.CountsAsRejection)
                .Where(s => withDraft.Contains(s.Draft.LeagueId))
                .Select(s => new { s.Draft.LeagueId, s.OtherOptions, s.AfterPickNumber })
                .ToListAsync(ct))
            .Select(s => (Pos: new Position(RankOf(s.LeagueId), s.AfterPickNumber), S: s))
            .OrderBy(x => x.Pos)
            .ToList();

        var cmp = StringComparer.OrdinalIgnoreCase;

        // Across seasons a mon shows its most recent tier; one season shows that season's tier
        // (the slot a pick was drafted into can differ from it after a retier).
        var recentTiers = leagueIds.Count > 1
            ? await PokemonTiers.MostRecentAsync(db, ct)
            : (await db.Pokemon
                    .Where(p => leagueIds.Contains(p.LeagueId))
                    .Select(p => new { p.Name, p.Tier })
                    .ToListAsync(ct))
                .ToDictionary(p => p.Name, p => p.Tier, cmp);
        string? TierShown(string name, string? seasonTier) =>
            recentTiers.TryGetValue(name, out var recent) ? recent.ToString() : seasonTier;

        // Every drafted mon (name -> its sprite, tier, dex, who drafted it, where it
        // went in the draft, and that coach and season, for the "mine" flag and the coach link). A later season's pick wins.
        var drafted = new Dictionary<string, (string? Sprite, string Tier, int Dex, string? Trainer, Position PickPos, string CoachId, int LeagueId)>(cmp);
        foreach (var (pos, p) in picks)
            if (!string.IsNullOrEmpty(p.Name)) drafted[p.Name] = (p.Sprite, p.Tier, p.DexNumber, p.Trainer, pos, p.CoachId, p.LeagueId);

        bool Mine(string coachId) => myId is not null && coachId == myId;

        // Rejections: every mon that appeared in a passed run (a pick's or a skip's
        // offered-but-not-taken options), plus the Tera types rejected alongside.
        // lastRejection tracks the draft position of each mon's most recent rejection.
        var rejections = new Dictionary<string, int>(cmp);
        var rejMeta = new Dictionary<string, (string? Sprite, string? Tier, int Dex)>(cmp);
        var lastRejection = new Dictionary<string, Position>(cmp);
        var teraRejected = new Dictionary<string, int>(cmp);
        var rejectionsBySeason = new Dictionary<int, Dictionary<string, int>>();

        void Scan(string? optionsJson, Position position)
        {
            if (string.IsNullOrEmpty(optionsJson)) return;
            List<Option>? opts;
            try { opts = JsonSerializer.Deserialize<List<Option>>(optionsJson, Json); }
            catch { return; }
            if (opts is null) return;
            foreach (var o in opts)
            {
                if (!string.IsNullOrEmpty(o.Name))
                {
                    rejections[o.Name] = rejections.GetValueOrDefault(o.Name) + 1;
                    if (!rejectionsBySeason.TryGetValue(position.Season, out var inSeason))
                        rejectionsBySeason[position.Season] = inSeason = new Dictionary<string, int>(cmp);
                    inSeason[o.Name] = inSeason.GetValueOrDefault(o.Name) + 1;
                    if (!rejMeta.ContainsKey(o.Name)) rejMeta[o.Name] = (o.Sprite, o.Tier, o.DexNumber);
                    lastRejection[o.Name] = lastRejection.TryGetValue(o.Name, out var last) && last.CompareTo(position) >= 0
                        ? last : position;
                }
                if (!string.IsNullOrEmpty(o.TeraType))
                    teraRejected[o.TeraType] = teraRejected.GetValueOrDefault(o.TeraType) + 1;
            }
        }
        // A rejection's "position" is how many picks had been made when it was
        // offered: the offering pick's own number, or a skip's AfterPickNumber.
        foreach (var (pos, p) in picks) Scan(p.OtherOptions, pos);
        foreach (var (pos, s) in skips) Scan(s.OtherOptions, pos);

        var draftedSeasons = picks
            .Where(x => !string.IsNullOrEmpty(x.P.Name))
            .GroupBy(x => x.P.Name, cmp)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Pos.Season).ToHashSet(), cmp);

        int RejectionsIn(int season, string name) =>
            rejectionsBySeason.TryGetValue(season, out var inSeason) ? inSeason.GetValueOrDefault(name) : 0;

        int RejectionsWhenDrafted(string name) =>
            draftedSeasons.TryGetValue(name, out var seasons) ? seasons.Sum(season => RejectionsIn(season, name)) : 0;

        (string? Sprite, string? Tier, int Dex) MetaOf(string name) =>
            drafted.TryGetValue(name, out var d) ? (d.Sprite, TierShown(name, d.Tier), d.Dex)
            : rejMeta.TryGetValue(name, out var r) ? (r.Sprite, TierShown(name, r.Tier), r.Dex)
            : (null, TierShown(name, null), 0);

        // Tera types among CHOSEN picks.
        var teraPicked = picks
            .Where(x => !string.IsNullOrEmpty(x.P.TeraType))
            .GroupBy(x => x.P.TeraType!, cmp)
            .ToDictionary(g => g.Key, g => g.Count(), cmp);

        // Instant picks: a pick whose mon was never passed over in that pick's season.
        // A mon is listed once with how many seasons it was an instant pick (times),
        // ordered by times (most first), then its earliest instant pick, then name.
        var instantPicks = picks
            .Where(x => !string.IsNullOrEmpty(x.P.Name) && RejectionsIn(x.Pos.Season, x.P.Name) == 0)
            .GroupBy(x => x.P.Name, cmp)
            .Select(g => (Name: g.Key, Times: g.Count(), First: g.Min(x => x.Pos)))
            .OrderByDescending(x => x.Times).ThenBy(x => x.First).ThenBy(x => x.Name, cmp)
            .Select(x =>
            {
                var d = drafted[x.Name];
                return new { name = x.Name, sprite = d.Sprite, dexNumber = d.Dex, tier = TierShown(x.Name, d.Tier), trainer = d.Trainer, coachId = d.CoachId, leagueId = d.LeagueId, mine = Mine(d.CoachId), times = x.Times };
            })
            .ToList();

        // Most rejected across everything (drafted or not). Ties break on how early
        // each mon's LAST rejection happened (earliest last-rejection first).
        // Undrafted mons have a null trainer, which the client renders "Undrafted".
        var mostRejected = rejections
            .OrderByDescending(r => r.Value).ThenBy(r => lastRejection.GetValueOrDefault(r.Key)).ThenBy(r => r.Key, cmp)
            .Take(MaxListed)
            .Select(r =>
            {
                var m = MetaOf(r.Key);
                var isDrafted = drafted.TryGetValue(r.Key, out var dd);
                return new { name = r.Key, sprite = m.Sprite, dexNumber = m.Dex, tier = m.Tier, trainer = isDrafted ? dd.Trainer : null, coachId = isDrafted ? dd.CoachId : null, leagueId = isDrafted ? dd.LeagueId : (int?)null, rejections = r.Value, drafted = isDrafted, mine = isDrafted && Mine(dd.CoachId) };
            })
            .ToList();

        // Put Me In Coach!!!: the most-passed-over mons that still got drafted.
        // A mon's count is its rejections only from seasons in which it was drafted.
        // Ties break on how LATE they were finally taken (latest pick first).
        var putMeInCoach = drafted
            .Select(d => new { Name = d.Key, d.Value.Sprite, d.Value.Tier, d.Value.Dex, d.Value.Trainer, d.Value.PickPos, d.Value.CoachId, d.Value.LeagueId, Rej = RejectionsWhenDrafted(d.Key) })
            .Where(x => x.Rej > 0)
            .OrderByDescending(x => x.Rej).ThenByDescending(x => x.PickPos).ThenBy(x => x.Name, cmp)
            .Take(MaxListed)
            .Select(x => new { name = x.Name, sprite = x.Sprite, dexNumber = x.Dex, tier = TierShown(x.Name, x.Tier), trainer = x.Trainer, coachId = x.CoachId, leagueId = x.LeagueId, rejections = x.Rej, mine = Mine(x.CoachId) })
            .ToList();

        // Undraftables: pool mons that never appeared in a single offer, not
        // drafted, and never once shown as an option to anyone. Ordered by tier
        // (S, A, B, C) then name. One row per name, from the latest season's pool.
        var appeared = new HashSet<string>(drafted.Keys, cmp);
        appeared.UnionWith(rejections.Keys);
        var pool = await db.Pokemon
            .Where(p => withDraft.Contains(p.LeagueId))
            .Select(p => new { p.LeagueId, p.Name, p.Sprite, p.DexNumber, p.Tier })
            .ToListAsync(ct);
        var undraftables = pool
            .Where(p => !string.IsNullOrEmpty(p.Name) && !appeared.Contains(p.Name))
            .GroupBy(p => p.Name, cmp)
            .Select(g => g.OrderByDescending(p => RankOf(p.LeagueId)).First())
            .OrderBy(p => recentTiers.TryGetValue(p.Name, out var recent) ? recent : p.Tier).ThenBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new { name = p.Name, sprite = p.Sprite, dexNumber = p.DexNumber, tier = TierShown(p.Name, p.Tier.ToString()), trainer = (string?)null, coachId = (string?)null, leagueId = (int?)null })
            .ToList();

        var teraMostPicked = teraPicked
            .OrderByDescending(t => t.Value).ThenBy(t => t.Key, cmp)
            .Select(t => new { type = t.Key, count = t.Value }).ToList();
        var teraMostRejected = teraRejected
            .OrderByDescending(t => t.Value).ThenBy(t => t.Key, cmp)
            .Select(t => new { type = t.Key, count = t.Value }).ToList();

        // Pick rate: of every time a type was offered (picked or rejected), the
        // share that was picked.
        var teraPickRate = teraPicked.Keys.Union(teraRejected.Keys, cmp)
            .Select(type =>
            {
                var picked = teraPicked.GetValueOrDefault(type);
                var rejected = teraRejected.GetValueOrDefault(type);
                var total = picked + rejected;
                return new { type, picked, rejected, rate = total == 0 ? 0.0 : (double)picked / total };
            })
            .OrderByDescending(t => t.rate).ThenByDescending(t => t.picked + t.rejected).ThenBy(t => t.type, cmp)
            .ToList();

        int? leagueId = leagueIds.Count == 1 ? leagueIds[0] : await Seasons.CurrentIdAsync(db, ct);
        return new
        {
            leagueId,
            totalPicks = picks.Count,
            pokemon = new { instantPicks, mostRejected, putMeInCoach, undraftables },
            tera = new { mostPicked = teraMostPicked, mostRejected = teraMostRejected, pickRate = teraPickRate },
            drafters = await DraftSpeed.ComputeAsync(db, withDraft, myId, ct),
        };
    }
}
