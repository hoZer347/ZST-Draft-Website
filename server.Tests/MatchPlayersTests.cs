using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Match = DraftLeague.Web.Models.Match;

namespace DraftLeague.Web.Tests;

/// <summary>
/// Every recorded game keeps who played it: the two coaches' ids and the Showdown
/// names on the log, home and away, through a report, its removal, a stats
/// recompute and a snapshot round trip.
/// </summary>
public class MatchPlayersTests : IAsyncLifetime
{
    private const string AliceId = "alice-id";
    private const string BobId = "bob-id";
    private const string StandIn = "stand-in";
    private static readonly string[] PlayerFields = ["homePlayerId", "awayPlayerId", "homePlayerName", "awayPlayerName"];

    private const string AliceOnFirstSide = """
        |player|p1|Alice|1|
        |player|p2|Bob|2|
        |poke|p1|Pikachu|item
        |poke|p1|Snorlax|item
        |poke|p2|Gengar|item
        |poke|p2|Blissey|item
        |start
        |switch|p1a: Pikachu|Pikachu|100/100
        |switch|p2a: Gengar|Gengar|100/100
        |turn|1
        |move|p1a: Pikachu|Thunderbolt|p2a: Gengar
        |-damage|p2a: Gengar|0 fnt
        |faint|p2a: Gengar
        |win|Alice
        """;

    private const string AliceOnSecondSide = """
        |player|p1|Bob|1|
        |player|p2|Alice|2|
        |poke|p1|Gengar|item
        |poke|p1|Blissey|item
        |poke|p2|Pikachu|item
        |poke|p2|Snorlax|item
        |start
        |switch|p1a: Gengar|Gengar|100/100
        |switch|p2a: Pikachu|Pikachu|100/100
        |turn|1
        |move|p2a: Pikachu|Thunderbolt|p1a: Gengar
        |-damage|p1a: Gengar|0 fnt
        |faint|p1a: Gengar
        |win|Alice
        """;

    private readonly DraftLeagueFactory _factory = new();
    private int _leagueId;
    private int _matchId;

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var seed = await SeasonSeed.SeasonAsync(db,
            (AliceId, "Alice's team"), ["Pikachu", "Snorlax"],
            (BobId, "Bob's team"), ["Gengar", "Blissey"]);
        // An unplayed game elsewhere keeps the regular season open after the report.
        var carol = new Team { LeagueId = seed.League.Id, Name = "Carol", CoachName = "Carol", CoachId = "carol" };
        var dave = new Team { LeagueId = seed.League.Id, Name = "Dave", CoachName = "Dave", CoachId = "dave" };
        db.Matches.Add(new Match { LeagueId = seed.League.Id, Week = 1, HomeTeam = carol, AwayTeam = dave });
        await db.SaveChangesAsync();
        (_leagueId, _matchId) = (seed.League.Id, seed.Match.Id);
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private async Task ReportAsync(string log)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Report-Secret", DraftLeagueFactory.ReportSecret);
        (await client.PostAsJsonAsync("/api/showdown/report", new { log })).EnsureSuccessStatusCode();
    }

    private async Task<Match> PlayedMatchAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Matches.Include(m => m.HomeTeam)
            .SingleAsync(m => m.LeagueId == _leagueId && m.HomeTeam.CoachId == AliceId);
    }

    private async Task EditMatchAsync(Action<Match> edit)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        edit(await db.Matches.SingleAsync(m => m.Id == _matchId));
        await db.SaveChangesAsync();
    }

    private static (string?, string?, string?, string?) Players(Match match) =>
        (match.HomePlayerId, match.AwayPlayerId, match.HomePlayerName, match.AwayPlayerName);

    private Task<HttpClient> AdminAsync() => _factory.SignedInAsAsync("admin", admin: true);

    [Fact]
    public async Task A_reported_game_records_who_played_each_side()
    {
        await ReportAsync(AliceOnFirstSide);

        Assert.Equal((AliceId, BobId, "Alice", "Bob"), Players(await PlayedMatchAsync()));
    }

    [Fact]
    public async Task The_names_follow_the_side_each_team_played_on()
    {
        await ReportAsync(AliceOnSecondSide);

        var match = await PlayedMatchAsync();
        Assert.Equal("p2", match.ReplayHomeSide);
        Assert.Equal((AliceId, BobId, "Alice", "Bob"), Players(match));
    }

    [Fact]
    public async Task Removing_a_result_forgets_who_played()
    {
        await ReportAsync(AliceOnFirstSide);

        (await (await AdminAsync()).DeleteAsync($"/api/matches/{_matchId}/replay")).EnsureSuccessStatusCode();

        var match = await PlayedMatchAsync();
        Assert.Equal(MatchResult.Pending, match.Result);
        Assert.Equal((null, null, null, null), Players(match));
    }

    [Fact]
    public async Task Recomputing_stats_fills_in_games_recorded_before_players_were_kept()
    {
        await ReportAsync(AliceOnFirstSide);
        await EditMatchAsync(m => (m.HomePlayerId, m.AwayPlayerId, m.HomePlayerName, m.AwayPlayerName) = (null, null, null, null));

        var res = await (await AdminAsync()).PostAsync($"/api/admin/leagues/{_leagueId}/recompute-stats", null);

        res.EnsureSuccessStatusCode();
        Assert.Equal(1, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("playersFilled").GetInt32());
        Assert.Equal((AliceId, BobId, "Alice", "Bob"), Players(await PlayedMatchAsync()));
    }

    [Fact]
    public async Task Recomputing_stats_keeps_a_stand_in_already_on_record()
    {
        await ReportAsync(AliceOnFirstSide);
        await EditMatchAsync(m => m.AwayPlayerId = StandIn);

        (await (await AdminAsync()).PostAsync($"/api/admin/leagues/{_leagueId}/recompute-stats", null)).EnsureSuccessStatusCode();

        Assert.Equal((AliceId, StandIn, "Alice", "Bob"), Players(await PlayedMatchAsync()));
    }

    [Fact]
    public async Task A_snapshot_keeps_who_played_through_save_and_restore()
    {
        await ReportAsync(AliceOnFirstSide);
        await EditMatchAsync(m => m.AwayPlayerId = StandIn);
        var admin = await AdminAsync();

        var snapshot = await admin.GetFromJsonAsync<JsonNode>($"/api/leagues/{_leagueId}/snapshot");
        (await admin.PostAsJsonAsync($"/api/leagues/{_leagueId}/snapshot", snapshot)).EnsureSuccessStatusCode();

        Assert.Equal((AliceId, StandIn, "Alice", "Bob"), Players(await PlayedMatchAsync()));
    }

    [Fact]
    public async Task An_older_snapshot_without_players_restores_them_from_the_coaches_and_the_log()
    {
        await ReportAsync(AliceOnFirstSide);
        var admin = await AdminAsync();
        var snapshot = (await admin.GetFromJsonAsync<JsonNode>($"/api/leagues/{_leagueId}/snapshot"))!;
        foreach (var match in snapshot["matches"]!.AsArray())
            foreach (var field in PlayerFields)
                Assert.True(match!.AsObject().Remove(field), $"the snapshot should carry {field}");

        (await admin.PostAsJsonAsync($"/api/leagues/{_leagueId}/snapshot", snapshot)).EnsureSuccessStatusCode();

        Assert.Equal((AliceId, BobId, "Alice", "Bob"), Players(await PlayedMatchAsync()));
    }
}
