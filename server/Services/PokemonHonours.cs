using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Each drafted mon's playoff record in its season: whether it was brought into a
/// playoff game, into a game of the final, and into the final its team won, and where
/// its team finished the regular season. A value the season can't settle yet (no
/// seeds, a series still open, a played game without its replay) is null, never zero.
/// </summary>
public static class PokemonHonours
{
    public sealed record Honours(
        int? Playoffs,
        int? Finals,
        int? Championships,
        int? Place);

    public static async Task<Dictionary<int, Honours>> LoadAsync(
        AppDbContext db,
        IReadOnlyList<int> leagueIds,
        CancellationToken ct = default)
    {
        var honours = new Dictionary<int, Honours>();
        foreach (var leagueId in leagueIds)
            foreach (var (pickId, pickHonours) in await SeasonAsync(db, leagueId, ct))
                honours[pickId] = pickHonours;
        return honours;
    }

    private static async Task<Dictionary<int, Honours>> SeasonAsync(
        AppDbContext db,
        int leagueId,
        CancellationToken ct)
    {
        var imported = await db.Leagues.Where(l => l.Id == leagueId).Select(l => l.Imported).SingleAsync(ct);
        var seeds = await db.Teams
            .Where(t => t.LeagueId == leagueId && t.PlayoffSeed != null)
            .ToDictionaryAsync(t => t.Id, t => t.PlayoffSeed!.Value, ct);
        var places = await PlacesAsync(db, leagueId, seeds.Count > 0, ct);
        var games = await db.Matches
            .Where(m => m.LeagueId == leagueId && m.PlayoffRound != null)
            .Select(m => new Match
            {
                Id = m.Id, PlayoffRound = m.PlayoffRound, PlayoffSlot = m.PlayoffSlot,
                HomeTeamId = m.HomeTeamId, AwayTeamId = m.AwayTeamId, Result = m.Result,
                HomeScore = m.HomeScore, AwayScore = m.AwayScore,
                ReplayHomeSide = m.ReplayHomeSide, ReplayLog = m.ReplayLog,
            })
            .ToListAsync(ct);
        var rounds = imported
            ? Playoffs.BuildAsPlayed(seeds, games)
            : Playoffs.Build([.. seeds.OrderBy(s => s.Value).Select(s => s.Key)], games);
        var bracket = Bracket.Of(seeds.Keys, rounds);

        var picks = await db.Picks
            .Include(p => p.PokemonEntry)
            .Include(p => p.PlayoffStat)
            .Where(p => p.Team.LeagueId == leagueId)
            .ToListAsync(ct);
        var broughtToPlayoffs = picks.Where(p => p.PlayoffStat is { GamesPlayed: > 0 }).Select(p => p.Id).ToHashSet();
        var unrecorded = games.Where(Unrecorded).SelectMany(g => new[] { g.HomeTeamId, g.AwayTeamId }).ToHashSet();
        var final = bracket.Final is { } slot ? FinalOf(slot, ReplayStatsScraper.PickMaps(picks)) : null;

        return picks.ToDictionary(p => p.Id, p => new Honours(
            Stage(bracket.Playoffs(p.TeamId), broughtToPlayoffs.Contains(p.Id), bracket.Live(p.TeamId) || unrecorded.Contains(p.TeamId)),
            Stage(bracket.Finals(p.TeamId), final?.Brought.Contains(p.Id) == true, bracket.Final?.Winner is null || final!.Unrecorded.Contains(p.TeamId)),
            Stage(bracket.Championships(p.TeamId), final?.Brought.Contains(p.Id) == true, final?.Unrecorded.Contains(p.TeamId) != false),
            places.TryGetValue(p.TeamId, out var place) ? place : null));
    }

    /// <summary>A mon's share of what its team reached: 1 if the team got there and the mon
    /// was brought, 0 if either is settled against it, null while it can't be told.</summary>
    private static int? Stage(
        int? teamReached,
        bool brought,
        bool openOrUnrecorded) =>
        teamReached switch
        {
            null => null,
            0 => 0,
            _ when brought => 1,
            _ => openOrUnrecorded ? null : 0,
        };

    /// <summary>Regular-season places, once the regular season is done (seeded, or every game in).</summary>
    private static async Task<Dictionary<int, int>> PlacesAsync(
        AppDbContext db,
        int leagueId,
        bool seeded,
        CancellationToken ct)
    {
        var regular = await db.Matches
            .Where(m => m.LeagueId == leagueId && m.PlayoffRound == null)
            .Select(m => m.Result)
            .ToListAsync(ct);
        if (!seeded && (regular.Count == 0 || regular.Contains(MatchResult.Pending)))
            return [];
        return (await Standings.RankAsync(db, leagueId, ct, includePlayoffs: false))
            .Select((r, i) => (r.TeamId, Place: i + 1))
            .ToDictionary(x => x.TeamId, x => x.Place);
    }

    /// <summary>A played game whose replay was never stored, so who was brought can't be read.</summary>
    private static bool Unrecorded(Match game) =>
        game.Result != MatchResult.Pending
            && (game.ReplayLog is null || game.ReplayHomeSide is null)
            && !Playoffs.IsForfeit(game);

    private sealed record FinalGames(HashSet<int> Brought, HashSet<int> Unrecorded);

    private static FinalGames FinalOf(
        Playoffs.Slot final,
        Dictionary<int, Dictionary<string, Pick>> pickMaps)
    {
        var brought = new HashSet<int>();
        var unrecorded = new HashSet<int>();
        foreach (var game in final.Games.Where(g => g.Result != MatchResult.Pending))
        {
            if (Unrecorded(game))
            {
                unrecorded.UnionWith([game.HomeTeamId, game.AwayTeamId]);
                continue;
            }
            if (Playoffs.IsForfeit(game))
                continue;
            var scraped = ReplayStatsScraper.ScrapeGame(game.ReplayLog!, game.ReplayHomeSide!, game.HomeTeamId, game.AwayTeamId, pickMaps);
            brought.UnionWith(scraped.Stats.Keys.Select(p => p.Id));
        }
        return new(brought, unrecorded);
    }

    /// <summary>What a laid-out bracket settles about each team. Without seeds there is
    /// no bracket and nothing is settled.</summary>
    private sealed record Bracket(HashSet<int>? Entrants, HashSet<int> Out, Playoffs.Slot? Final)
    {
        public static Bracket Of(
            IEnumerable<int> seeded,
            List<List<Playoffs.Slot>> rounds)
        {
            if (rounds.Count == 0)
                return new(null, [], null);
            var beaten = rounds.SelectMany(r => r)
                .Where(s => s.Winner is not null && s.Home is not null && s.Away is not null)
                .Select(s => s.Winner!.TeamId == s.Home!.TeamId ? s.Away!.TeamId : s.Home!.TeamId);
            return new([.. seeded], [.. beaten], rounds[^1][0]);
        }

        public int? Playoffs(int teamId) => Entrants is null ? null : Entrants.Contains(teamId) ? 1 : 0;

        public int? Finals(int teamId)
        {
            if (Entrants is null)
                return null;
            if (Final!.Home?.TeamId == teamId || Final.Away?.TeamId == teamId)
                return 1;
            if (Final.Home is not null && Final.Away is not null)
                return 0;
            return Live(teamId) ? null : 0;
        }

        public int? Championships(int teamId)
        {
            if (Entrants is null)
                return null;
            if (Final!.Winner is { } winner)
                return winner.TeamId == teamId ? 1 : 0;
            return Live(teamId) ? null : 0;
        }

        /// <summary>Still to play: in the bracket, unbeaten, and the final undecided.</summary>
        public bool Live(int teamId) =>
            Entrants is not null
                && Entrants.Contains(teamId)
                && !Out.Contains(teamId)
                && Final!.Winner is null;
    }
}
