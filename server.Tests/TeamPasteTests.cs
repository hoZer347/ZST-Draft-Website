using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Match = DraftLeague.Web.Models.Match;

namespace DraftLeague.Web.Tests;

/// <summary>
/// Team pastes: the collected file imported and linked to its games, the teams recorded
/// matches were played with kept in step, and the query the rest of the site reads them by.
/// </summary>
public class TeamPasteTests : IAsyncLifetime
{
    private const string HomeCoach = "111";
    private const string AwayCoach = "222";
    private const string Helper = "333";
    private const string HomeExport = """
        Charizard-Mega-X @ Charizardite X
        Ability: Tough Claws
        Level: 50
        Tera Type: Dragon
        EVs: 252 Atk / 4 Def / 252 Spe
        Jolly Nature
        - Dragon Dance
        - Flare Blitz

        Mega Slowbro
        Ability: Regenerator
        - Scald

        Ho-Oh @ Heavy-Duty Boots
        - Sacred Fire
        """;
    private const string AwayExport = """
        Landorus-Therian @ Choice Scarf
        - Earthquake
        """;
    private const string BattleExport = """
        Pikachu @ Light Ball
        - Thunderbolt
        """;
    private const string OtherBattleExport = """
        Gengar @ Focus Sash
        - Shadow Ball
        """;

    private readonly DraftLeagueFactory _factory = new();
    private HttpClient _admin = null!;
    private SeasonSeed.Seeded _seed = null!;
    private Match _second = null!;

    public async Task InitializeAsync()
    {
        _admin = await _factory.SignedInAsAsync("importer", admin: true);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        _seed = await SeasonSeed.SeasonAsync(db, (HomeCoach, "Alice"), ["Pikachu"], (AwayCoach, "Bob"), ["Gengar"]);
        _second = new Match { LeagueId = _seed.League.Id, Week = 1, HomeTeamId = _seed.Home.Id, AwayTeamId = _seed.Away.Id };
        db.Matches.Add(_second);
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private string League => _seed.League.Name;

    private JsonObject Game(int game, string side, string how, int week = 1) => new()
    {
        ["season"] = League, ["week"] = week, ["playoffRound"] = null, ["playoffSlot"] = null,
        ["homeCoachId"] = HomeCoach, ["awayCoachId"] = AwayCoach, ["game"] = game, ["side"] = side, ["how"] = how,
    };

    private JsonObject Paste(string key, string coach, string export, string postedAt, params JsonObject[] games) => new()
    {
        ["key"] = key, ["source"] = key.StartsWith("results:") ? "match-results" : "discord", ["season"] = League,
        ["coachId"] = coach, ["authorId"] = Helper, ["author"] = "helper", ["postedAt"] = postedAt,
        ["url"] = "https://pokepast.es/" + key.Replace(":", ""), ["title"] = "Team", ["messageUrl"] = null,
        ["label"] = "week 1", ["export"] = export, ["games"] = new JsonArray(games),
    };

    private string FilePath()
    {
        var config = _factory.Services.GetRequiredService<IConfiguration>();
        return TeamPasteStore.FilePath(config);
    }

    private void WriteFile(int schema, params JsonObject[] pastes)
    {
        var path = FilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new JsonObject { ["schema"] = schema, ["pastes"] = new JsonArray(pastes) }.ToJsonString());
    }

    private async Task<JsonObject> ImportAsync()
    {
        var res = await _admin.PostAsync("/api/admin/pastes/import", null);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private async Task<JsonArray> QueryAsync(string query = "")
    {
        var res = await _admin.GetAsync("/api/pastes" + query);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JsonArray>())!;
    }

    private async Task WithDbAsync(Func<AppDbContext, Task> act)
    {
        using var scope = _factory.Services.CreateScope();
        await act(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private void WriteStandardFile() => WriteFile(TeamPasteStore.SchemaVersion,
        Paste("discord:1:0", HomeCoach, HomeExport, "2020-02-01T10:00:00+00:00", Game(1, "home", "team"), Game(2, "home", "reused")),
        Paste("discord:2:0", AwayCoach, AwayExport, "2020-02-01T09:00:00+00:00", Game(2, "away", "team")),
        Paste("results:3:x:0", AwayCoach, AwayExport, "2020-02-02T09:00:00+00:00", Game(1, "away", "results"), Game(1, "away", "results", week: 9)),
        Paste("discord:4:0", HomeCoach, HomeExport, "2020-01-20T09:00:00+00:00"));

    [Fact]
    public async Task Import_stores_each_paste_with_its_sets_and_links_it_to_the_game_its_key_names()
    {
        WriteStandardFile();

        var counts = await ImportAsync();

        Assert.Equal(4, (int)counts["pastes"]!);
        Assert.Equal(4, (int)counts["links"]!);
        Assert.Equal(1, (int)counts["unresolved"]!);
        var all = await QueryAsync();
        Assert.Equal(["discord40", "discord20", "discord10", "results3x0"],
            all.Select(p => ((string)p!["url"]!).Split('/')[^1]));
        var home = all[2]!;
        Assert.Equal("Alice", (string)home["coachName"]!);
        Assert.Equal("Discord", (string)home["source"]!);
        var sets = home["sets"]!.AsArray();
        Assert.Equal(["Charizard-Mega-X", "Mega Slowbro", "Ho-Oh"], sets.Select(s => (string)s!["species"]!));
        Assert.Equal(["charizardmegax", "slowbromega", "hooh"], sets.Select(s => (string)s!["speciesId"]!));
        Assert.Equal(["charizard", "slowbro", "hooh"], sets.Select(s => (string)s!["baseSpeciesId"]!));
        var first = sets[0]!;
        Assert.Equal("Charizardite X", (string)first["item"]!);
        Assert.Equal("Tough Claws", (string)first["ability"]!);
        Assert.Equal("Dragon", (string)first["teraType"]!);
        Assert.Equal("Jolly", (string)first["nature"]!);
        Assert.Equal(50, (int)first["level"]!);
        Assert.Equal(["Dragon Dance", "Flare Blitz"], first["moves"]!.AsArray().Select(m => (string)m!));
        Assert.Equal(
            [(_seed.Match.Id, "Team"), (_second.Id, "Reused")],
            home["games"]!.AsArray().Select(g => ((int)g!["matchId"]!, (string)g["how"]!)));
    }

    [Fact]
    public async Task Importing_again_changes_nothing_and_a_paste_dropped_from_the_file_goes()
    {
        WriteStandardFile();
        await ImportAsync();
        var before = (await QueryAsync()).ToJsonString();

        await ImportAsync();
        Assert.Equal(before, (await QueryAsync()).ToJsonString());

        WriteFile(TeamPasteStore.SchemaVersion,
            Paste("discord:1:0", HomeCoach, AwayExport, "2020-02-01T10:00:00+00:00", Game(1, "home", "team")));
        await ImportAsync();
        var left = Assert.Single(await QueryAsync());
        Assert.Equal(["Landorus-Therian"], left!["sets"]!.AsArray().Select(s => (string)s!["species"]!));
        Assert.Single(left["games"]!.AsArray());
        await WithDbAsync(async db => Assert.Equal(1, await db.TeamPasteSets.CountAsync()));
    }

    [Fact]
    public async Task The_query_filters_by_species_or_its_base_coach_season_match_and_source()
    {
        WriteStandardFile();
        await ImportAsync();

        Assert.Equal(2, (await QueryAsync("?species=Charizard")).Count);
        Assert.Equal(2, (await QueryAsync("?species=Mega%20Slowbro")).Count);
        Assert.Empty(await QueryAsync("?species=Slowking"));
        Assert.Equal(2, (await QueryAsync($"?coach={AwayCoach}")).Count);
        Assert.Equal(4, (await QueryAsync($"?season={Uri.EscapeDataString(League)}")).Count);
        Assert.Equal(4, (await QueryAsync($"?season={_seed.League.Id}")).Count);
        Assert.Empty(await QueryAsync("?season=Nope"));
        Assert.Equal(2, (await QueryAsync($"?matchId={_second.Id}")).Count);
        Assert.Single(await QueryAsync("?source=match-results"));
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/api/pastes?source=carrier-pigeon")).StatusCode);
    }

    [Fact]
    public async Task The_query_needs_a_signed_in_user_and_the_import_an_admin()
    {
        WriteStandardFile();
        var coach = await _factory.SignedInAsAsync(HomeCoach);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/pastes")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await coach.GetAsync("/api/pastes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await coach.PostAsync("/api/admin/pastes/import", null)).StatusCode);
    }

    [Fact]
    public async Task The_import_is_not_found_without_the_file_and_refused_on_a_bad_one()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsync("/api/admin/pastes/import", null)).StatusCode);

        WriteFile(TeamPasteStore.SchemaVersion + 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsync("/api/admin/pastes/import", null)).StatusCode);

        File.WriteAllText(FilePath(), "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsync("/api/admin/pastes/import", null)).StatusCode);
    }

    [Fact]
    public async Task A_recorded_match_side_gets_a_battle_paste_that_follows_its_export()
    {
        var leagueId = _seed.League.Id;
        var reportedAt = new DateTimeOffset(2020, 2, 3, 0, 0, 0, TimeSpan.Zero);
        await WithDbAsync(async db =>
        {
            var match = await db.Matches.SingleAsync(m => m.Id == _seed.Match.Id);
            match.HomeTeamExport = BattleExport;
            match.ReportedAt = reportedAt;
            await db.SaveChangesAsync();
            await TeamPasteStore.SyncBattleAsync(db, leagueId, default);
            await TeamPasteStore.SyncBattleAsync(db, leagueId, default);
        });

        var battle = Assert.Single(await QueryAsync("?source=battle"))!;
        Assert.Equal(HomeCoach, (string)battle["coachId"]!);
        Assert.Equal(reportedAt, battle["postedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(["pikachu"], battle["sets"]!.AsArray().Select(s => (string)s!["speciesId"]!));
        var link = Assert.Single(battle["games"]!.AsArray())!;
        Assert.Equal((_seed.Match.Id, "home", "Battle"), ((int)link["matchId"]!, (string)link["side"]!, (string)link["how"]!));

        await WithDbAsync(async db =>
        {
            var match = await db.Matches.SingleAsync(m => m.Id == _seed.Match.Id);
            match.HomeTeamExport = OtherBattleExport;
            await db.SaveChangesAsync();
            await TeamPasteStore.SyncBattleAsync(db, leagueId, default);
        });
        battle = Assert.Single(await QueryAsync("?source=battle"))!;
        Assert.Equal(["gengar"], battle["sets"]!.AsArray().Select(s => (string)s!["speciesId"]!));
        Assert.Single(battle["games"]!.AsArray());

        await WithDbAsync(async db =>
        {
            var match = await db.Matches.SingleAsync(m => m.Id == _seed.Match.Id);
            match.HomeTeamExport = null;
            await db.SaveChangesAsync();
            await TeamPasteStore.SyncBattleAsync(db, leagueId, default);
            Assert.Equal(0, await db.TeamPasteSets.CountAsync());
        });
        Assert.Empty(await QueryAsync("?source=battle"));
    }

    [Fact]
    public async Task The_import_keeps_battle_pastes()
    {
        await WithDbAsync(async db =>
        {
            var match = await db.Matches.SingleAsync(m => m.Id == _seed.Match.Id);
            match.AwayTeamExport = BattleExport;
            await db.SaveChangesAsync();
        });
        WriteStandardFile();

        await ImportAsync();
        await ImportAsync();

        Assert.Single(await QueryAsync("?source=battle"));
        Assert.Equal(5, (await QueryAsync()).Count);
    }

    [Fact]
    public async Task Deleting_a_match_drops_its_links_but_keeps_the_pastes()
    {
        WriteStandardFile();
        await ImportAsync();

        await WithDbAsync(db => db.Matches.Where(m => m.Id == _second.Id).ExecuteDeleteAsync());

        Assert.Equal(4, (await QueryAsync()).Count);
        Assert.Empty(await QueryAsync($"?matchId={_second.Id}"));
        await WithDbAsync(async db => Assert.Equal(2, await db.TeamPasteGames.CountAsync()));
    }

    [Theory]
    [InlineData("Charizard-Mega-X", "charizardmegax", "charizard")]
    [InlineData("Mega Charizard X", "charizardmegax", "charizard")]
    [InlineData("Primal Groudon", "groudonprimal", "groudon")]
    [InlineData("Landorus-Therian", "landorustherian", "landorus")]
    [InlineData("Ho-Oh", "hooh", "hooh")]
    [InlineData("Chi-Yu", "chiyu", "chiyu")]
    [InlineData("Kommo-o-Totem", "kommoototem", "kommoo")]
    [InlineData("Mr. Mime-Galar", "mrmimegalar", "mrmime")]
    public void A_species_reads_as_its_showdown_id_and_its_family(string species, string id, string family)
    {
        Assert.Equal(id, TeamPasteStore.SpeciesId(species));
        Assert.Equal(family, TeamPasteStore.BaseSpeciesId(species));
    }
}
