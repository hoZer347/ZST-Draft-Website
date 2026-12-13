using System.Net;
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
/// /api/showdown/started: our Showdown server POSTs a battle's log at team preview.
/// Only the pending official match the site would record and score is marked live,
/// using the same recognition as the end-of-battle report.
/// </summary>
public sealed class ShowdownStartedTests : DraftScenarioBase
{
    private const string Room = "battle-gen9championszstseason4-101";
    private const string OtherRoom = "battle-gen9championszstseason4-102";
    private const string LeagueTier = "|tier|[Gen 9 Champions] NatDex ZST Season 4\n";
    private const string ScrimsTier = "|tier|[Gen 9 Champions] NatDex Scrims\n";
    private const string RandomTier = "|tier|[Gen 9 Champions] NatDex Random ZST\n";

    private const string Preview = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Snorlax|item
        |poke|p2|Gengar|item
        |poke|p2|Blissey|item
        |teampreview
        """;

    private const string Swapped = """
        |player|p1|Bob|2|
        |player|p2|Alice|1|
        |poke|p1|Gengar|item
        |poke|p1|Blissey|item
        |poke|p2|Pikachu|item
        |poke|p2|Snorlax|item
        |teampreview
        """;

    private const string Finished = Preview + """

        |start
        |switch|p1a: Pikachu|Pikachu|100/100
        |switch|p2a: Gengar|Gengar|100/100
        |turn|1
        |faint|p2a: Gengar
        |win|Alice
        """;

    private const string Strangers = """
        |player|p1|DraftTester|1|
        |player|p2|DraftNetLive|2|
        |poke|p1|Garchomp|item
        |poke|p1|Dragonite|item
        |poke|p2|Kingambit|item
        |poke|p2|Toxapex|item
        |teampreview
        """;

    private const string MinorityShare = """
        |player|p1|DraftTester|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Garchomp|item
        |poke|p1|Dragonite|item
        |poke|p2|Gengar|item
        |poke|p2|Blissey|item
        |teampreview
        """;

    private const string AliceVsCarol = """
        |player|p1|Alice|1|
        |player|p2|Carol|3|
        |poke|p1|Pikachu|item
        |poke|p1|Snorlax|item
        |poke|p2|Eevee|item
        |poke|p2|Ditto|item
        |teampreview
        """;

    private const string NoOpponentYet = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Snorlax|item
        |teampreview
        """;

    private HttpClient Client(string? secret = DraftLeagueFactory.ReportSecret)
    {
        var client = Factory.CreateClient();
        if (secret is not null) client.DefaultRequestHeaders.Add("X-Report-Secret", secret);
        return client;
    }

    private Task<HttpResponseMessage> StartedAsync(string log, string roomId = Room, string? secret = DraftLeagueFactory.ReportSecret)
        => Client(secret).PostAsJsonAsync("/api/showdown/started", new { log, roomId });

    private async Task<JsonElement> StartedBodyAsync(string log, string roomId = Room)
    {
        var res = await StartedAsync(log, roomId);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<SeasonSeed.Seeded> SeedAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var seed = await SeasonSeed.SeasonAsync(db,
            ("alice", "Alice"), ["Pikachu", "Snorlax"],
            ("bob", "Bob"), ["Gengar", "Blissey"]);

        var carol = new Team { LeagueId = seed.League.Id, Name = "Carol", CoachName = "Carol", CoachId = "carol" };
        var dave = new Team { LeagueId = seed.League.Id, Name = "Dave", CoachName = "Dave", CoachId = "dave" };
        db.Teams.AddRange(carol, dave);
        await db.SaveChangesAsync();
        var draft = await db.Drafts.FirstAsync(d => d.LeagueId == seed.League.Id);
        var pickNumber = await db.Picks.Where(p => p.DraftId == draft.Id).MaxAsync(p => p.PickNumber);
        foreach (var mon in new[] { "Eevee", "Ditto" })
        {
            var entry = new PokemonEntry
            {
                LeagueId = seed.League.Id, Name = mon, Tier = Tier.C,
                Sprite = mon.ToLowerInvariant(), DraftedByTeamId = carol.Id, DexNumber = 1,
            };
            db.Picks.Add(new Pick { DraftId = draft.Id, PickNumber = ++pickNumber, TeamId = carol.Id, PokemonEntry = entry, Tier = Tier.C });
        }
        db.Matches.Add(new Match { LeagueId = seed.League.Id, Week = 1, HomeTeamId = carol.Id, AwayTeamId = dave.Id });
        await db.SaveChangesAsync();
        return seed;
    }

    private async Task<Match> MatchAsync(int id)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Matches.AsNoTracking().FirstAsync(m => m.Id == id);
    }

    private async Task<List<Match>> LiveAsync(int leagueId)
    {
        using var scope = Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Matches.AsNoTracking()
            .Where(m => m.LeagueId == leagueId && m.LiveBattleRoom != null).ToListAsync();
    }

    [Fact]
    public async Task An_official_match_at_team_preview_is_marked_live()
    {
        var seed = await SeedAsync();
        var before = DateTimeOffset.UtcNow;

        var body = await StartedBodyAsync(LeagueTier + Preview);

        Assert.True(body.GetProperty("announced").GetBoolean());
        Assert.Equal(seed.Match.Id, Int(body, "id"));
        var match = await MatchAsync(seed.Match.Id);
        Assert.Equal(Room, match.LiveBattleRoom);
        Assert.True(match.LiveBattleStartedAt >= before);
        Assert.Equal(MatchResult.Pending, match.Result);
    }

    [Fact]
    public async Task Sides_are_recognised_whichever_coach_is_p1()
    {
        var seed = await SeedAsync();

        var body = await StartedBodyAsync(Swapped);

        Assert.True(body.GetProperty("announced").GetBoolean());
        Assert.Equal(seed.Match.Id, Int(body, "id"));
    }

    [Fact]
    public async Task A_later_battle_for_the_same_match_keeps_the_first_start_time()
    {
        var seed = await SeedAsync();
        await StartedBodyAsync(Preview);
        var first = (await MatchAsync(seed.Match.Id)).LiveBattleStartedAt;

        var again = await StartedBodyAsync(Preview, OtherRoom);

        Assert.True(again.GetProperty("announced").GetBoolean());
        var match = await MatchAsync(seed.Match.Id);
        Assert.Equal(first, match.LiveBattleStartedAt);
        Assert.Equal(OtherRoom, match.LiveBattleRoom);
    }

    [Fact]
    public async Task Rejects_a_start_with_no_or_wrong_secret()
    {
        await SeedAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await StartedAsync(Preview, secret: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StartedAsync(Preview, secret: "nope")).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("lobby")]
    [InlineData("battle-UPPER-1")]
    [InlineData("battle-1/../x")]
    public async Task Rejects_a_room_id_that_is_not_a_battle(string roomId)
    {
        var seed = await SeedAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await StartedAsync(Preview, roomId)).StatusCode);
        Assert.Empty(await LiveAsync(seed.League.Id));
    }

    [Fact]
    public async Task Rejects_a_blank_log()
    {
        await SeedAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await StartedAsync(" ")).StatusCode);
    }

    public static TheoryData<string> NotOfficial => new()
    {
        ScrimsTier + Preview,
        RandomTier + Preview,
        Strangers,
        MinorityShare,
        AliceVsCarol,
        NoOpponentYet,
        Finished,
    };

    [Theory]
    [MemberData(nameof(NotOfficial))]
    public async Task Battles_the_site_would_not_record_are_not_announced(string log)
    {
        var seed = await SeedAsync();

        var body = await StartedBodyAsync(log);

        Assert.False(body.GetProperty("announced").GetBoolean());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("reason").GetString()));
        Assert.Empty(await LiveAsync(seed.League.Id));
    }

    [Fact]
    public async Task A_recorded_match_is_never_announced_as_a_redo()
    {
        var seed = await SeedAsync();
        (await Client().PostAsJsonAsync("/api/showdown/report", new { log = Finished })).EnsureSuccessStatusCode();
        Assert.NotEqual(MatchResult.Pending, (await MatchAsync(seed.Match.Id)).Result);

        var body = await StartedBodyAsync(Preview);

        Assert.False(body.GetProperty("announced").GetBoolean());
        Assert.Empty(await LiveAsync(seed.League.Id));
    }

    [Fact]
    public async Task Each_game_of_a_playoff_series_is_marked_on_its_own_match()
    {
        var seed = await SeedAsync();
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Matches.Where(m => m.LeagueId == seed.League.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Result, MatchResult.HomeWin));
            await db.Teams.Where(t => t.Id == seed.Home.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.PlayoffSeed, 1));
            await db.Teams.Where(t => t.Id == seed.Away.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.PlayoffSeed, 2));
            await Playoffs.SyncAsync(db, seed.League.Id);
        }

        var game1 = await StartedBodyAsync(Preview);
        (await Client().PostAsJsonAsync("/api/showdown/report", new { log = Finished })).EnsureSuccessStatusCode();
        var game2 = await StartedBodyAsync(Preview, OtherRoom);

        using var check = Factory.Services.CreateScope();
        var games = await check.ServiceProvider.GetRequiredService<AppDbContext>().Matches.AsNoTracking()
            .Where(m => m.LeagueId == seed.League.Id && m.PlayoffRound != null).OrderBy(m => m.Id).ToListAsync();
        Assert.True(game1.GetProperty("announced").GetBoolean());
        Assert.True(game2.GetProperty("announced").GetBoolean());
        Assert.Equal(games[0].Id, Int(game1, "id"));
        Assert.Equal(games[1].Id, Int(game2, "id"));
        Assert.Equal([Room, OtherRoom], games.Take(2).Select(g => g.LiveBattleRoom));
    }
}
