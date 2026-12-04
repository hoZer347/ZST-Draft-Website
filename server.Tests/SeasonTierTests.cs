using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// A Pokemon's tier across seasons: Cloyster was drafted at C in a past season and has
/// been B in the pool since; Lapras was passed over at C then and is A now; Snorlax was
/// drafted at C then and has left the pool. One season shows the tier it had in that
/// season; every season together shows the most recent tier.
/// </summary>
public sealed class SeasonTierTests : IAsyncLifetime
{
    private const string Me = "me-coach";
    private const string AllSeasons = "all";
    private const string Cloyster = "Cloyster";
    private const string Lapras = "Lapras";
    private const string Snorlax = "Snorlax";
    private const string Gengar = "Gengar";
    private const int GamesPlayed = 1;
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);

    private readonly DraftLeagueFactory _factory = new();
    private int _pastId;

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Leagues.ExecuteDeleteAsync();

        var past = new League
        {
            Name = "Past", OwnerId = "owner", Imported = true,
            CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge,
        };
        var current = new League { Name = "Current", OwnerId = "owner" };
        db.Leagues.AddRange(past, current);
        await db.SaveChangesAsync();
        _pastId = past.Id;

        var pastPool = Pool(past, (Cloyster, Tier.C), (Lapras, Tier.C), (Snorlax, Tier.C));
        var currentPool = Pool(current, (Cloyster, Tier.B), (Lapras, Tier.A), (Gengar, Tier.A));
        db.Pokemon.AddRange(pastPool.Values.Concat(currentPool.Values));

        var pastTeam = new Team { LeagueId = past.Id, Name = "Past Team", CoachName = "Old", CoachId = "old-coach" };
        var currentTeam = new Team { LeagueId = current.Id, Name = "Current Team", CoachName = "New", CoachId = "new-coach" };
        db.Teams.AddRange(pastTeam, currentTeam);
        var pastDraft = new Draft { LeagueId = past.Id, State = DraftState.Complete };
        var currentDraft = new Draft { LeagueId = current.Id, State = DraftState.Complete };
        db.Drafts.AddRange(pastDraft, currentDraft);
        await db.SaveChangesAsync();

        var cloyster = Picked(pastDraft, pastTeam, 1, pastPool[Cloyster], Passed(pastPool[Lapras]));
        var snorlax = Picked(pastDraft, pastTeam, 2, pastPool[Snorlax]);
        db.Picks.AddRange(cloyster, snorlax, Picked(currentDraft, currentTeam, 1, currentPool[Gengar]));
        await db.SaveChangesAsync();
        db.PokemonStats.AddRange(
            new PokemonStat { PickId = cloyster.Id, GamesPlayed = GamesPlayed },
            new PokemonStat { PickId = snorlax.Id, GamesPlayed = GamesPlayed });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private static Dictionary<string, PokemonEntry> Pool(
        League league,
        params (string Name, Tier Tier)[] mons) =>
        mons.ToDictionary(
            m => m.Name,
            m => new PokemonEntry
            {
                LeagueId = league.Id, Name = m.Name, Tier = m.Tier, Sprite = m.Name.ToLowerInvariant(), DexNumber = 1,
            });

    private static object Passed(PokemonEntry mon) =>
        new { name = mon.Name, sprite = mon.Sprite, dexNumber = mon.DexNumber, tier = mon.Tier.ToString() };

    private static Pick Picked(
        Draft draft,
        Team team,
        int number,
        PokemonEntry mon,
        params object[] passed) =>
        new()
        {
            DraftId = draft.Id, TeamId = team.Id, PickNumber = number, PokemonEntry = mon, Tier = mon.Tier,
            OtherOptions = passed.Length == 0 ? null : JsonSerializer.Serialize(passed),
        };

    private async Task<JsonElement> GetAsync(string path)
    {
        var client = await _factory.SignedInAsAsync(Me);
        return await client.GetFromJsonAsync<JsonElement>(path);
    }

    private static string? TierIn(
        JsonElement draftStats,
        string list,
        string name) =>
        draftStats.GetProperty("pokemon").GetProperty(list).EnumerateArray()
            .Single(e => e.GetProperty("name").GetString() == name)
            .GetProperty("tier").GetString();

    private static JsonElement StatsRow(
        JsonElement rows,
        string name) =>
        rows.EnumerateArray().Single(r => r.GetProperty("pokemon").GetString() == name);

    [Fact]
    public async Task Draft_stats_for_every_season_show_each_Pokemons_most_recent_tier()
    {
        var stats = await GetAsync($"/api/draft-stats?season={AllSeasons}");

        Assert.Equal("B", TierIn(stats, "instantPicks", Cloyster));
        Assert.Equal("A", TierIn(stats, "mostRejected", Lapras));
        Assert.Equal("C", TierIn(stats, "instantPicks", Snorlax));
    }

    [Fact]
    public async Task Draft_stats_for_one_season_show_the_tier_each_Pokemon_had_then()
    {
        var stats = await GetAsync($"/api/draft-stats?season={_pastId}");

        Assert.Equal("C", TierIn(stats, "instantPicks", Cloyster));
        Assert.Equal("C", TierIn(stats, "mostRejected", Lapras));
    }

    [Fact]
    public async Task Stats_rows_keep_their_seasons_tier_and_carry_the_most_recent_one()
    {
        var rows = await GetAsync($"/api/stats?season={AllSeasons}");

        var cloyster = StatsRow(rows, Cloyster);
        Assert.Equal("C", cloyster.GetProperty("tier").GetString());
        Assert.Equal("B", cloyster.GetProperty("currentTier").GetString());
        Assert.Equal("C", StatsRow(rows, Snorlax).GetProperty("currentTier").GetString());
    }

    [Fact]
    public async Task The_random_pool_tiers_each_Pokemon_by_its_most_recent_tier()
    {
        var mons = (await _factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/showdown/random-pool"))
            .GetProperty("mons").EnumerateArray();

        var cloyster = mons.Single(m => m.GetProperty("name").GetString() == Cloyster);
        Assert.Equal("B", cloyster.GetProperty("tier").GetString());
    }
}
