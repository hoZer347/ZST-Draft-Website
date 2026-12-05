using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Match = DraftLeague.Web.Models.Match;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The pool the Random ZST team generator draws from (/api/showdown/random-pool):
/// every mon drafted in any season, tiered by its most recent season, and every
/// stored team paste, newest season first, with who brought it and when. Random ZST games
/// are practice games.
/// </summary>
public class RandomPoolTests : DraftScenarioBase
{
    private const string OldPaste = "Garchomp @ Choice Scarf\nAbility: Rough Skin\n- Earthquake\n";
    private const string NewPaste = "Garchomp @ Life Orb\nAbility: Rough Skin\n- Dragon Claw\n";
    private const string GengarPaste = "Gengar @ Focus Sash\nAbility: Cursed Body\n- Shadow Ball\n";
    private const string DiscordPaste = "Gengar @ Life Orb\nAbility: Cursed Body\n- Sludge Bomb\n";
    private static readonly DateTimeOffset OldSeasonStart = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NewSeasonStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private async Task SeedTwoSeasonsAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var oldSeason = await SeasonAsync(db, "Old Season", OldSeasonStart);
        var newSeason = await SeasonAsync(db, "New Season", NewSeasonStart);

        Pick(db, oldSeason, "Garchomp", Tier.B);
        Pick(db, oldSeason, "Gengar", Tier.C).ReplacedAt = OldSeasonStart;
        Pick(db, newSeason, "Garchomp", Tier.A);
        db.Pokemon.Add(new PokemonEntry { LeagueId = newSeason.League.Id, Name = "Pikachu", Sprite = "pikachu", Tier = Tier.C, DexNumber = 25 });

        db.Matches.Add(Fixture(oldSeason, OldPaste, GengarPaste));
        db.Matches.Add(Fixture(newSeason, null, NewPaste));
        db.Matches.Add(Fixture(newSeason, null, null));
        db.TeamPastes.Add(Collected(oldSeason, "discord:gengar", DiscordPaste));
        db.TeamPastes.Add(Collected(newSeason, "discord:garchomp", NewPaste));
        await db.SaveChangesAsync();
        await TeamPasteStore.SyncBattleAsync(db, oldSeason.League.Id, CancellationToken.None);
        await TeamPasteStore.SyncBattleAsync(db, newSeason.League.Id, CancellationToken.None);
    }

    private sealed record Season(League League, Draft Draft, Team Home, Team Away)
    {
        public int PickCount;
    }

    private static async Task<Season> SeasonAsync(AppDbContext db, string name, DateTimeOffset createdAt)
    {
        var league = new League { Name = name, OwnerId = "owner", CreatedAt = createdAt };
        db.Leagues.Add(league);
        await db.SaveChangesAsync();
        var home = new Team { LeagueId = league.Id, Name = $"{name} Home", CoachName = "Alice", CoachId = "alice" };
        var away = new Team { LeagueId = league.Id, Name = $"{name} Away", CoachName = "Bob", CoachId = "bob" };
        var draft = new Draft { LeagueId = league.Id };
        db.Teams.AddRange(home, away);
        db.Drafts.Add(draft);
        await db.SaveChangesAsync();
        return new Season(league, draft, home, away);
    }

    private static Pick Pick(AppDbContext db, Season season, string mon, Tier tier)
    {
        var entry = new PokemonEntry
        {
            LeagueId = season.League.Id, Name = mon, Sprite = mon.ToLowerInvariant(), Tier = tier,
            DraftedByTeamId = season.Home.Id, DexNumber = 1,
        };
        db.Pokemon.Add(entry);
        var pick = new Pick { DraftId = season.Draft.Id, PickNumber = ++season.PickCount, TeamId = season.Home.Id, PokemonEntry = entry, Tier = tier };
        db.Picks.Add(pick);
        return pick;
    }

    private static Match Fixture(Season season, string? homeExport, string? awayExport, int week = 1) => new()
    {
        LeagueId = season.League.Id, Week = week,
        HomeTeamId = season.Home.Id, AwayTeamId = season.Away.Id,
        HomeTeamExport = homeExport, AwayTeamExport = awayExport,
    };

    private static TeamPaste Collected(Season season, string key, string export) => new()
    {
        LeagueId = season.League.Id, CoachId = "bob", CoachName = "Bob",
        Source = PasteSource.Discord, SourceKey = key, Export = export,
    };

    private async Task<Tier> CurrentPoolTierAsync(string mon)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await Seasons.CurrentPool(db).Where(p => p.Name == mon).Select(p => p.Tier).SingleAsync();
    }

    private async Task<JsonElement> PoolAsync() =>
        await Factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/showdown/random-pool");

    [Fact]
    public async Task The_pool_lists_every_drafted_mon_once_with_its_most_recent_tier()
    {
        await SeedTwoSeasonsAsync();
        var mons = (await PoolAsync()).GetProperty("mons").EnumerateArray().ToList();

        var garchomp = Assert.Single(mons, m => Str(m, "slug") == "garchomp");
        Assert.Equal("A", Str(garchomp, "tier"));
        var gengar = Assert.Single(mons, m => Str(m, "slug") == "gengar");
        Assert.Equal((await CurrentPoolTierAsync("Gengar")).ToString(), Str(gengar, "tier"));
        Assert.DoesNotContain(mons, m => Str(m, "slug") == "pikachu");
    }

    [Fact]
    public async Task The_pool_carries_every_stored_paste_once_newest_season_first()
    {
        await SeedTwoSeasonsAsync();
        var pastes = (await PoolAsync()).GetProperty("pastes").EnumerateArray().Select(p => Str(p, "export")).ToList();

        Assert.Equal(NewPaste, pastes[0]);
        Assert.Equal([OldPaste, GengarPaste, DiscordPaste], pastes.Skip(1).Order());
    }

    private async Task<Dictionary<string, List<string>>> OriginsAsync() =>
        (await PoolAsync()).GetProperty("pastes").EnumerateArray().ToDictionary(
            p => Str(p, "export")!,
            p => p.GetProperty("origins").EnumerateArray()
                .Select(o => $"{Str(o, "trainer")} S{o.GetProperty("season").GetInt32()} W{o.GetProperty("week").GetInt32()}")
                .ToList());

    private async Task<(int Old, int New)> SeasonNumbersAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var numbers = await Seasons.NumbersAsync(db);
        var ids = await db.Leagues.Where(l => l.Name == "Old Season" || l.Name == "New Season").ToDictionaryAsync(l => l.Name, l => l.Id);
        return (numbers[ids["Old Season"]], numbers[ids["New Season"]]);
    }

    [Fact]
    public async Task Each_paste_carries_who_brought_it_and_in_which_season_and_week()
    {
        await SeedTwoSeasonsAsync();
        var (old, @new) = await SeasonNumbersAsync();
        var origins = await OriginsAsync();

        Assert.True(old < @new);
        Assert.Equal([$"Alice S{old} W1"], origins[OldPaste]);
        Assert.Equal([$"Bob S{old} W1"], origins[GengarPaste]);
        Assert.Equal([$"Bob S{@new} W1"], origins[NewPaste]);
        Assert.Empty(origins[DiscordPaste]);
    }

    [Fact]
    public async Task Seasons_are_numbered_oldest_first()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var newer = await SeasonAsync(db, "Newer", NewSeasonStart);
        var older = await SeasonAsync(db, "Older", OldSeasonStart);

        var numbers = await Seasons.NumbersAsync(db);

        Assert.Equal(numbers[older.League.Id] + 1, numbers[newer.League.Id]);
        Assert.Equal(Enumerable.Range(1, numbers.Count), numbers.Values.Order());
    }

    [Fact]
    public async Task A_paste_brought_to_several_weeks_lists_each_week_once_in_order()
    {
        await SeedTwoSeasonsAsync();
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var oldSeason = await db.Leagues.SingleAsync(l => l.Name == "Old Season");
            var home = await db.Teams.SingleAsync(t => t.LeagueId == oldSeason.Id && t.CoachId == "alice");
            var away = await db.Teams.SingleAsync(t => t.LeagueId == oldSeason.Id && t.CoachId == "bob");
            foreach (var week in new[] { 5, 3, 3 })
                db.Matches.Add(new Match { LeagueId = oldSeason.Id, Week = week, HomeTeamId = home.Id, AwayTeamId = away.Id, HomeTeamExport = OldPaste });
            await db.SaveChangesAsync();
            await TeamPasteStore.SyncBattleAsync(db, oldSeason.Id, CancellationToken.None);
        }
        var (old, _) = await SeasonNumbersAsync();

        Assert.Equal([$"Alice S{old} W1", $"Alice S{old} W3", $"Alice S{old} W5"], (await OriginsAsync())[OldPaste]);
    }

    [Fact]
    public async Task A_playoff_game_names_its_round_and_a_regular_one_none()
    {
        await SeedTwoSeasonsAsync();
        const int playoffWeek = 9;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var oldSeason = await db.Leagues.SingleAsync(l => l.Name == "Old Season");
            var teams = await db.Teams.Where(t => t.LeagueId == oldSeason.Id).ToListAsync();
            var home = teams.Single(t => t.CoachId == "alice");
            var away = teams.Single(t => t.CoachId == "bob");
            (home.PlayoffSeed, away.PlayoffSeed) = (1, 2);
            db.Matches.Add(new Match
            {
                LeagueId = oldSeason.Id, Week = playoffWeek, PlayoffRound = 1, PlayoffSlot = 0,
                HomeTeamId = home.Id, AwayTeamId = away.Id, HomeTeamExport = OldPaste,
            });
            await db.SaveChangesAsync();
            await TeamPasteStore.SyncBattleAsync(db, oldSeason.Id, CancellationToken.None);
        }

        var origins = (await PoolAsync()).GetProperty("pastes").EnumerateArray()
            .Single(p => Str(p, "export") == OldPaste).GetProperty("origins").EnumerateArray()
            .Select(o => (o.GetProperty("week").GetInt32(), Str(o, "round")))
            .ToList();

        Assert.Equal(new List<(int, string?)> { (1, null), (playoffWeek, "Final") }, origins);
    }

    [Fact]
    public async Task The_trainer_is_the_coach_s_current_name()
    {
        await SeedTwoSeasonsAsync();
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var renamed = await db.Teams.SingleAsync(t => t.League.Name == "New Season" && t.CoachId == "alice");
            renamed.CoachName = "Alicia";
            await db.SaveChangesAsync();
        }
        var (old, _) = await SeasonNumbersAsync();

        Assert.Equal([$"Alicia S{old} W1"], (await OriginsAsync())[OldPaste]);
    }

    [Fact]
    public async Task The_pool_marks_megas_and_Shedinja_as_tera_barred()
    {
        await SeedTwoSeasonsAsync();
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var season = await SeasonAsync(db, "Barred Season", NewSeasonStart.AddDays(1));
            Pick(db, season, "Shedinja", Tier.C);
            Pick(db, season, "M-Gardevoir", Tier.C);
            await db.SaveChangesAsync();
        }
        var mons = (await PoolAsync()).GetProperty("mons").EnumerateArray().ToList();

        var barred = mons.Where(m => m.GetProperty("teraBarred").GetBoolean()).Select(m => Str(m, "name")).Order();
        Assert.Equal(["M-Gardevoir", "Shedinja"], barred);
        Assert.Contains(mons, m => Str(m, "slug") == "garchomp");
    }

    [Fact]
    public async Task The_pool_is_public()
    {
        var response = await Factory.CreateClient().GetAsync("/api/showdown/random-pool");
        response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("[Gen 9 Champions] NatDex Random ZST", true)]
    [InlineData("[Gen 9 Champions] NatDex Scrims", true)]
    [InlineData("[Gen 9 Champions] NatDex ZST Season 4", false)]
    public void Random_ZST_and_Scrims_are_practice_formats(string format, bool practice)
    {
        Assert.Equal(practice, ReplayScorer.IsPracticeFormat($"|tier|{format}\n|win|Alice\n"));
    }
}
