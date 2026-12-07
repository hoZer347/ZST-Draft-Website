using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// GET /api/tier-shifts: a season's tiers against the season before it by CreatedAt,
/// from each season's own pool rows. Fresh DB per test.
/// </summary>
public class TierShiftsTests : DraftScenarioBase
{
    private const string Coach = "alice";
    private const string Owner = "owner";
    private const string Earliest = "ZST 1";
    private const string Middle = "ZST 2";
    private static readonly TimeSpan EarliestAge = TimeSpan.FromDays(600);
    private static readonly TimeSpan MiddleAge = TimeSpan.FromDays(300);

    private sealed record Mon(string Name, Tier Tier, string? Sprite = null, int Dex = 0);

    private static readonly Mon[] EarliestPool =
    [
        new("Gengar", Tier.A, "gengar-old", 94),
        new("Snorlax", Tier.S),
        new("Pikachu", Tier.C),
        new("Eevee", Tier.B),
        new("Mew", Tier.S, "mew", 151),
        new("Aron", Tier.C),
    ];

    private static readonly Mon[] MiddlePool =
    [
        new("gengar", Tier.S, "gengar", 94),
        new("Snorlax", Tier.B),
        new("Pikachu", Tier.C),
        new("Eevee", Tier.A),
        new("Zekrom", Tier.A, "zekrom", 644),
        new("Abra", Tier.C),
    ];

    // Inserted middle first so the earliest season has the higher id: the order is by CreatedAt.
    private async Task<(int Earliest, int Middle)> SeedTwoPastSeasonsAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var middle = await AddSeasonAsync(db, Middle, MiddleAge, MiddlePool);
        var earliest = await AddSeasonAsync(db, Earliest, EarliestAge, EarliestPool);
        Assert.True(earliest > middle);
        return (earliest, middle);
    }

    private static async Task<int> AddSeasonAsync(
        AppDbContext db,
        string name,
        TimeSpan age,
        IEnumerable<Mon> pool)
    {
        var league = new League
        {
            Name = name,
            OwnerId = Owner,
            CreatedAt = DateTimeOffset.UtcNow - age,
            Imported = true,
        };
        db.Leagues.Add(league);
        await db.SaveChangesAsync();
        foreach (var mon in pool)
        {
            db.Pokemon.Add(new PokemonEntry
            {
                LeagueId = league.Id,
                Name = mon.Name,
                Tier = mon.Tier,
                Sprite = mon.Sprite,
                DexNumber = mon.Dex,
            });
        }
        await db.SaveChangesAsync();
        return league.Id;
    }

    private static List<JsonElement> Shifts(JsonElement body) =>
        body.GetProperty("shifts").EnumerateArray().ToList();

    [Fact]
    public async Task Tier_shifts_require_authentication()
    {
        var res = await Factory.CreateClient().GetAsync("/api/tier-shifts");

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task A_season_lists_every_rise_drop_entry_and_exit_against_the_season_before_it()
    {
        var (earliest, middle) = await SeedTwoPastSeasonsAsync();
        var client = await Factory.SignedInAsAsync(Coach);

        var body = await client.GetFromJsonAsync<JsonElement>($"/api/tier-shifts?season={middle}");

        Assert.Equal(middle, Int(body.GetProperty("season"), "id"));
        Assert.Equal(Middle, Str(body.GetProperty("season"), "name"));
        Assert.Equal(earliest, Int(body.GetProperty("previous"), "id"));
        Assert.Equal(Earliest, Str(body.GetProperty("previous"), "name"));
        var rows = Shifts(body)
            .Select(s => (Str(s, "name"), Str(s, "from"), Str(s, "to"), Str(s, "change")))
            .ToList();
        Assert.Equal(
            [
                ("gengar", "A", "S", "up"),
                ("Eevee", "B", "A", "up"),
                ("Snorlax", "S", "B", "down"),
                ("Zekrom", null, "A", "added"),
                ("Abra", null, "C", "added"),
                ("Mew", "S", null, "removed"),
                ("Aron", "C", null, "removed"),
            ],
            rows);
    }

    [Fact]
    public async Task A_shift_shows_the_sprite_of_the_season_the_mon_is_in()
    {
        var (_, middle) = await SeedTwoPastSeasonsAsync();
        var client = await Factory.SignedInAsAsync(Coach);

        var shifts = Shifts(await client.GetFromJsonAsync<JsonElement>($"/api/tier-shifts?season={middle}"));

        var gengar = shifts.Single(s => Str(s, "name") == "gengar");
        Assert.Equal("gengar", Str(gengar, "sprite"));
        Assert.Equal(94, Int(gengar, "dexNumber"));
        var mew = shifts.Single(s => Str(s, "name") == "Mew");
        Assert.Equal("mew", Str(mew, "sprite"));
        Assert.Equal(151, Int(mew, "dexNumber"));
    }

    [Fact]
    public async Task The_earliest_season_has_no_previous_season_and_no_shifts()
    {
        var (earliest, _) = await SeedTwoPastSeasonsAsync();
        var client = await Factory.SignedInAsAsync(Coach);

        var body = await client.GetFromJsonAsync<JsonElement>($"/api/tier-shifts?season={earliest}");

        Assert.Equal(earliest, Int(body.GetProperty("season"), "id"));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("previous").ValueKind);
        Assert.Empty(Shifts(body));
    }

    [Fact]
    public async Task No_season_means_the_current_season_against_the_newest_past_one()
    {
        var (_, middle) = await SeedTwoPastSeasonsAsync();
        int currentId;
        HashSet<string> currentNames;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            currentId = (await Seasons.CurrentIdAsync(db))!.Value;
            currentNames = db.Pokemon.Where(p => p.LeagueId == currentId).Select(p => p.Name).ToHashSet();
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var byDefault = await client.GetStringAsync("/api/tier-shifts");
        var byId = await client.GetStringAsync($"/api/tier-shifts?season={currentId}");

        Assert.Equal(byDefault, byId);
        var body = JsonDocument.Parse(byDefault).RootElement;
        Assert.Equal(currentId, Int(body.GetProperty("season"), "id"));
        Assert.Equal(middle, Int(body.GetProperty("previous"), "id"));
        Assert.All(
            Shifts(body).Where(s => Str(s, "change") == "removed"),
            s => Assert.DoesNotContain(Str(s, "name"), currentNames));
    }

    [Fact]
    public async Task A_season_with_the_same_tiers_as_the_one_before_has_no_shifts()
    {
        int later;
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await AddSeasonAsync(db, Earliest, EarliestAge, EarliestPool);
            later = await AddSeasonAsync(db, Middle, MiddleAge, EarliestPool);
        }
        var client = await Factory.SignedInAsAsync(Coach);

        var body = await client.GetFromJsonAsync<JsonElement>($"/api/tier-shifts?season={later}");

        Assert.Equal(Earliest, Str(body.GetProperty("previous"), "name"));
        Assert.Empty(Shifts(body));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("999999")]
    [InlineData("ZST")]
    public async Task Tier_shifts_for_no_single_season_are_not_found(string season)
    {
        var client = await Factory.SignedInAsAsync(Coach);

        var res = await client.GetAsync($"/api/tier-shifts?season={season}");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    private static async Task<Dictionary<string, JsonElement>> PoolShiftsAsync(
        HttpClient client,
        int season)
    {
        var pool = await client.GetFromJsonAsync<JsonElement[]>($"/api/pool?season={season}");
        return pool!.ToDictionary(p => Str(p, "name")!, p => p.GetProperty("shift"));
    }

    private static (string? From, string? To, string? Change) ShiftOf(JsonElement shift) =>
        (Str(shift, "from"), Str(shift, "to"), Str(shift, "change"));

    [Fact]
    public async Task A_past_seasons_pool_rows_carry_their_rise_drop_or_entry()
    {
        var (_, middle) = await SeedTwoPastSeasonsAsync();
        var client = await Factory.SignedInAsAsync(Coach);

        var shifts = await PoolShiftsAsync(client, middle);

        Assert.Equal(("A", "S", "up"), ShiftOf(shifts["gengar"]));
        Assert.Equal(("B", "A", "up"), ShiftOf(shifts["Eevee"]));
        Assert.Equal(("S", "B", "down"), ShiftOf(shifts["Snorlax"]));
        Assert.Equal((null, "A", "added"), ShiftOf(shifts["Zekrom"]));
        Assert.Equal(JsonValueKind.Null, shifts["Pikachu"].ValueKind);
        Assert.DoesNotContain("Mew", shifts.Keys);
    }

    [Fact]
    public async Task The_earliest_seasons_pool_rows_have_no_shift()
    {
        var (earliest, _) = await SeedTwoPastSeasonsAsync();
        var client = await Factory.SignedInAsAsync(Coach);

        var shifts = await PoolShiftsAsync(client, earliest);

        Assert.All(shifts.Values, s => Assert.Equal(JsonValueKind.Null, s.ValueKind));
    }

    [Fact]
    public async Task Pool_row_shifts_are_the_tier_shifts_of_every_mon_still_in_the_pool()
    {
        var (_, middle) = await SeedTwoPastSeasonsAsync();
        var client = await Factory.SignedInAsAsync(Coach);

        var listed = Shifts(await client.GetFromJsonAsync<JsonElement>($"/api/tier-shifts?season={middle}"))
            .Where(s => Str(s, "change") != TierShifts.Removed)
            .ToDictionary(s => Str(s, "name")!, ShiftOf);
        var marked = (await PoolShiftsAsync(client, middle))
            .Where(p => p.Value.ValueKind != JsonValueKind.Null)
            .ToDictionary(p => p.Key, p => ShiftOf(p.Value));

        Assert.Equal(listed.OrderBy(p => p.Key), marked.OrderBy(p => p.Key));
    }
}
