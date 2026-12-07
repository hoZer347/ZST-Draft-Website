using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The admin tier editor. The site owns every mon's tier in each season: the Sheet supplies
/// the mon list and profiles, and its Tier column only seeds a current season that has no
/// pokédex yet. An edit applies to the season it names, moves the mon in or out of that
/// season's pool at once, never touches another season, and leaves a drafted mon in the slot
/// it was drafted into. Imported seasons are frozen. Views that know the
/// season show the tier it has in that season; views without one show the most recent tier.
/// </summary>
public sealed class PokedexTiersTests : IAsyncLifetime
{
    private const string Admin = "tiers-admin";
    private const string Coach = "mecoach";
    private const string Other = "tiers-other";
    private const string AllSeasons = "all";
    private const string Gengar = "Gengar";
    private const string Lapras = "Lapras";
    private const string Cloyster = "Cloyster";
    private const string Mewtwo = "Mewtwo";
    private const string Rattata = "Rattata";
    private const string Darkrai = "M-Darkrai";
    private const string Pikachu = "Pikachu";
    private const string Mew = "Mew";
    private const string Slowbro = "Slowbro";
    private const int LaprasHp = 130;
    private const int ChangedHp = 131;
    private const int GamesPlayed = 1;
    private const int UnknownSeason = 999999;
    private const string UntieredLabel = "Untiered";
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);

    private readonly SheetFactory _factory = new();
    private int _pastId;
    private int _currentId;
    private int _currentDraftId;

    public async Task InitializeAsync()
    {
        _factory.Sheet = SheetFactory.Csv(
            (94, "A", Gengar, "gengar", 60),
            (131, "A", Lapras, "lapras", LaprasHp),
            (91, "C", Cloyster, "cloyster", 50),
            (150, "X", Mewtwo, "mewtwo", 106),
            (19, "Z", Rattata, "rattata", 30),
            (491, "?", Darkrai, "darkraimega", 70),
            (25, "C", Pikachu, "pikachu", 35),
            (80, "B", Slowbro, "slowbro", 95));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Leagues.ExecuteDeleteAsync();

        var past = new League { Name = "Past", OwnerId = "owner", CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge };
        var current = new League { Name = "Current", OwnerId = "owner" };
        db.Leagues.AddRange(past, current);
        await db.SaveChangesAsync();
        _pastId = past.Id;
        _currentId = current.Id;

        var pastPool = Pool(past, (Gengar, Tier.B), (Lapras, Tier.C), (Cloyster, Tier.C));
        var currentPool = Pool(current, (Gengar, Tier.A), (Lapras, Tier.B), (Cloyster, Tier.C), (Slowbro, Tier.B));
        db.Pokemon.AddRange(pastPool.Values.Concat(currentPool.Values));
        db.Pokedex.Add(new PokedexEntry { LeagueId = past.Id, Name = Gengar, Tier = PokedexTier.B, Sprite = "gengar" });

        var pastTeam = new Team { LeagueId = past.Id, Name = "Past Team", CoachName = "Me", CoachId = Coach };
        var currentTeam = new Team { LeagueId = current.Id, Name = "Current Team", CoachName = "Me", CoachId = Coach };
        db.Teams.AddRange(pastTeam, currentTeam);
        var pastDraft = new Draft { LeagueId = past.Id, State = DraftState.Complete };
        var currentDraft = new Draft { LeagueId = current.Id, State = DraftState.Complete };
        db.Drafts.AddRange(pastDraft, currentDraft);
        await db.SaveChangesAsync();
        _currentDraftId = currentDraft.Id;

        pastPool[Gengar].DraftedByTeamId = pastTeam.Id;
        currentPool[Gengar].DraftedByTeamId = currentTeam.Id;
        var pastPick = Picked(pastDraft, pastTeam, pastPool[Gengar]);
        var currentPick = Picked(currentDraft, currentTeam, currentPool[Gengar]);
        db.Picks.AddRange(pastPick, currentPick);
        db.OfferedOptions.Add(new OfferedOption { DraftId = currentDraft.Id, TeamId = currentTeam.Id, PokemonEntryId = currentPool[Slowbro].Id, Tier = Tier.B });
        await db.SaveChangesAsync();
        db.PokemonStats.AddRange(
            new PokemonStat { PickId = pastPick.Id, GamesPlayed = GamesPlayed },
            new PokemonStat { PickId = currentPick.Id, GamesPlayed = GamesPlayed });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    // ── fixtures ─────────────────────────────────────────────────────────

    private static Dictionary<string, PokemonEntry> Pool(
        League league,
        params (string Name, Tier Tier)[] mons) =>
        mons.ToDictionary(
            m => m.Name,
            m => new PokemonEntry
            {
                LeagueId = league.Id, Name = m.Name, Tier = m.Tier, Sprite = m.Name.ToLowerInvariant(), DexNumber = 1,
            });

    private static Pick Picked(
        Draft draft,
        Team team,
        PokemonEntry mon) =>
        new() { DraftId = draft.Id, TeamId = team.Id, PickNumber = 1, PokemonEntry = mon, Tier = mon.Tier };

    private async Task<HttpClient> AdminAsync() => await _factory.SignedInAsAsync(Admin, admin: true);

    private static string Season(int? season) => season is null ? "" : $"?season={season}";

    private async Task<JsonElement[]> ListAsync(int? season = null)
    {
        var client = await AdminAsync();
        return (await client.GetFromJsonAsync<JsonElement[]>($"/api/admin/pokedex{Season(season)}"))!;
    }

    private static JsonElement Row(
        IEnumerable<JsonElement> rows,
        string name) =>
        rows.Single(r => r.GetProperty("name").GetString() == name);

    private async Task<HttpResponseMessage> SetTierAsync(
        string name,
        string tier,
        HttpClient? client = null,
        int? season = null)
    {
        var id = Row(await ListAsync(season), name).GetProperty("id").GetInt32();
        client ??= await AdminAsync();
        return await client.PutAsJsonAsync($"/api/admin/pokedex/{id}{Season(season)}", new { tier });
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        using var scope = _factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<int> ClearPastPokedexAsync() =>
        WithDbAsync(db => db.Pokedex.Where(p => p.LeagueId == _pastId).ExecuteDeleteAsync());

    private Task<Dictionary<string, Tier>> PoolTiersAsync(int leagueId) =>
        WithDbAsync(db => db.Pokemon.Where(p => p.LeagueId == leagueId).ToDictionaryAsync(p => p.Name, p => p.Tier));

    private Task<Dictionary<string, PokedexTier>> PokedexTiersAsync(int leagueId) =>
        WithDbAsync(db => db.Pokedex.Where(p => p.LeagueId == leagueId).ToDictionaryAsync(p => p.Name, p => p.Tier));

    private async Task<PokedexSync.Result> SyncAsync(int leagueId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PokedexSync>().RefreshAsync(leagueId);
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        var client = await _factory.SignedInAsAsync(Coach);
        return await client.GetFromJsonAsync<JsonElement>(path);
    }

    private async Task<JsonElement> CurrentPickAsync()
    {
        var state = await GetAsync($"/api/drafts/{_currentDraftId}");
        return state.GetProperty("picks").EnumerateArray().Single(p => p.GetProperty("name").GetString() == Gengar);
    }

    // ── admin only ───────────────────────────────────────────────────────

    [Fact]
    public async Task Listing_the_pokedex_needs_an_admin()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/admin/pokedex")).StatusCode);
        var coach = await _factory.SignedInAsAsync(Other);
        Assert.Equal(HttpStatusCode.Forbidden, (await coach.GetAsync("/api/admin/pokedex")).StatusCode);
    }

    [Fact]
    public async Task Editing_a_tier_needs_an_admin()
    {
        var coach = await _factory.SignedInAsAsync(Other);
        var res = await SetTierAsync(Lapras, "S", coach);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal(PokedexTier.B, (await PokedexTiersAsync(_currentId))[Lapras]);
        Assert.Equal(Tier.B, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task Anonymous_edits_are_refused()
    {
        await ListAsync();
        var res = await _factory.CreateClient().PutAsJsonAsync("/api/admin/pokedex/1", new { tier = "S" });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    // ── the listing ──────────────────────────────────────────────────────

    [Fact]
    public async Task The_listing_holds_every_sheet_mon_with_every_tier_kind()
    {
        var rows = await ListAsync();

        Assert.Equal("A", Row(rows, Gengar).GetProperty("tier").GetString());
        Assert.Equal("X", Row(rows, Mewtwo).GetProperty("tier").GetString());
        Assert.Equal("Z", Row(rows, Rattata).GetProperty("tier").GetString());
        Assert.Equal("Untiered", Row(rows, Darkrai).GetProperty("tier").GetString());
        Assert.Equal("C", Row(rows, Pikachu).GetProperty("tier").GetString());
        Assert.Equal("darkraimega", Row(rows, Darkrai).GetProperty("sprite").GetString());
        Assert.Equal(491, Row(rows, Darkrai).GetProperty("dex").GetInt32());
        Assert.Equal(8, rows.Length);
    }

    [Fact]
    public async Task The_listing_is_ordered_by_name()
    {
        var names = (await ListAsync()).Select(r => r.GetProperty("name").GetString()!).ToList();
        Assert.Equal(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase), names);
    }

    [Fact]
    public async Task Drafted_and_offered_mons_are_flagged()
    {
        var rows = await ListAsync();

        Assert.True(Row(rows, Gengar).GetProperty("drafted").GetBoolean());
        Assert.True(Row(rows, Slowbro).GetProperty("drafted").GetBoolean());
        Assert.False(Row(rows, Lapras).GetProperty("drafted").GetBoolean());
        Assert.False(Row(rows, Mewtwo).GetProperty("drafted").GetBoolean());
    }

    [Fact]
    public async Task The_first_listing_seeds_tiers_from_the_pool_before_the_sheet()
    {
        _factory.Sheet = _factory.Sheet.Replace($"131,A,{Lapras}", $"131,S,{Lapras}");

        var rows = await ListAsync();

        Assert.Equal("B", Row(rows, Lapras).GetProperty("tier").GetString());
        Assert.Equal(Tier.B, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task A_sheet_mon_in_S_to_C_that_the_pool_lacked_enters_the_pool_on_the_first_listing()
    {
        await ListAsync();

        var pool = await PoolTiersAsync(_currentId);
        Assert.Equal(Tier.C, pool[Pikachu]);
        Assert.DoesNotContain(Mewtwo, pool.Keys);
        Assert.DoesNotContain(Rattata, pool.Keys);
        Assert.DoesNotContain(Darkrai, pool.Keys);
    }

    // ── editing ──────────────────────────────────────────────────────────

    [Fact]
    public async Task An_edit_within_S_to_C_retiers_the_pool_mon()
    {
        var res = await SetTierAsync(Lapras, "S");

        res.EnsureSuccessStatusCode();
        var row = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("S", row.GetProperty("tier").GetString());
        Assert.Equal(Lapras, row.GetProperty("name").GetString());
        Assert.Equal(PokedexTier.S, (await PokedexTiersAsync(_currentId))[Lapras]);
        Assert.Equal(Tier.S, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task An_edit_shows_on_the_tier_list()
    {
        (await SetTierAsync(Lapras, "S")).EnsureSuccessStatusCode();

        var pool = await GetAsync("/api/pool");
        var lapras = pool.EnumerateArray().Single(m => m.GetProperty("name").GetString() == Lapras);
        Assert.Equal("S", lapras.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task Banning_a_pool_mon_takes_it_out_of_the_pool()
    {
        (await SetTierAsync(Lapras, "X")).EnsureSuccessStatusCode();

        Assert.Equal(PokedexTier.X, (await PokedexTiersAsync(_currentId))[Lapras]);
        Assert.DoesNotContain(Lapras, (await PoolTiersAsync(_currentId)).Keys);
    }

    [Theory]
    [InlineData("Z", PokedexTier.Z)]
    [InlineData("Untiered", PokedexTier.Untiered)]
    public async Task Moving_a_pool_mon_out_of_S_to_C_takes_it_out_of_the_pool(
        string tier,
        PokedexTier expected)
    {
        (await SetTierAsync(Lapras, tier)).EnsureSuccessStatusCode();

        Assert.Equal(expected, (await PokedexTiersAsync(_currentId))[Lapras]);
        Assert.DoesNotContain(Lapras, (await PoolTiersAsync(_currentId)).Keys);
    }

    [Fact]
    public async Task Unbanning_a_mon_puts_it_in_the_pool_with_its_profile()
    {
        (await SetTierAsync(Mewtwo, "A")).EnsureSuccessStatusCode();

        var mewtwo = await WithDbAsync(db => db.Pokemon.SingleAsync(p => p.LeagueId == _currentId && p.Name == Mewtwo));
        Assert.Equal(Tier.A, mewtwo.Tier);
        Assert.Equal("mewtwo", mewtwo.Sprite);
        Assert.Equal(150, mewtwo.DexNumber);
        Assert.Equal(106, mewtwo.Hp);
        Assert.Null(mewtwo.DraftedByTeamId);
    }

    [Fact]
    public async Task A_banned_then_restored_mon_returns_to_the_pool()
    {
        (await SetTierAsync(Lapras, "X")).EnsureSuccessStatusCode();
        (await SetTierAsync(Lapras, "B")).EnsureSuccessStatusCode();

        Assert.Equal(Tier.B, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Theory]
    [InlineData("Q")]
    [InlineData("")]
    [InlineData("SS")]
    public async Task An_unknown_tier_is_a_bad_request(string tier)
    {
        var res = await SetTierAsync(Lapras, tier);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(PokedexTier.B, (await PokedexTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task An_unknown_mon_is_not_found()
    {
        await ListAsync();
        var client = await AdminAsync();

        var res = await client.PutAsJsonAsync("/api/admin/pokedex/999999", new { tier = "S" });

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    // ── drafted mons ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(Gengar, "X")]
    [InlineData(Gengar, "Z")]
    [InlineData(Gengar, "Untiered")]
    [InlineData(Slowbro, "X")]
    public async Task A_mon_drafted_or_on_offer_this_season_cannot_leave_the_pool(
        string name,
        string tier)
    {
        var before = (await PoolTiersAsync(_currentId))[name];

        var res = await SetTierAsync(name, tier);

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal(before, (await PoolTiersAsync(_currentId))[name]);
        Assert.Equal((PokedexTier)before, (await PokedexTiersAsync(_currentId))[name]);
    }

    [Fact]
    public async Task A_drafted_mon_retiered_stays_on_its_team()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var gengar = await WithDbAsync(db => db.Pokemon.SingleAsync(p => p.LeagueId == _currentId && p.Name == Gengar));
        Assert.Equal(Tier.S, gengar.Tier);
        Assert.NotNull(gengar.DraftedByTeamId);
    }

    [Fact]
    public async Task A_drafted_mon_retiered_keeps_the_slot_it_was_drafted_into()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var slot = await WithDbAsync(db => db.Picks.Where(p => p.PokemonEntry.Name == Gengar && p.Draft.LeagueId == _currentId)
            .Select(p => p.Tier).SingleAsync());
        Assert.Equal(Tier.A, slot);
    }

    [Fact]
    public async Task The_draft_board_shows_the_season_tier_and_the_slot()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var pick = await CurrentPickAsync();
        Assert.Equal("S", pick.GetProperty("tier").GetString());
        Assert.Equal("A", pick.GetProperty("slot").GetString());
    }

    [Fact]
    public async Task An_untouched_pick_has_the_same_tier_and_slot()
    {
        var pick = await CurrentPickAsync();
        Assert.Equal("A", pick.GetProperty("tier").GetString());
        Assert.Equal("A", pick.GetProperty("slot").GetString());
    }

    [Fact]
    public async Task The_team_page_shows_the_season_tier()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var team = await GetAsync($"/api/players/{Coach}/team");
        var gengar = team.GetProperty("mons").EnumerateArray().Single(m => m.GetProperty("name").GetString() == Gengar);
        Assert.Equal("S", gengar.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task The_showdown_roster_keeps_the_drafted_slot()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();
        await _factory.SignedInAsAsync(Coach);

        var roster = await _factory.CreateClient().GetFromJsonAsync<JsonElement>($"/api/showdown/roster/{Coach}");
        var gengar = roster.GetProperty("mons").EnumerateArray().Single(m => m.GetProperty("name").GetString() == Gengar);
        Assert.Equal("A", gengar.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task This_seasons_stats_show_the_season_tier()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var rows = await GetAsync($"/api/stats?season={_currentId}");
        var gengar = rows.EnumerateArray().Single(r => r.GetProperty("pokemon").GetString() == Gengar);
        Assert.Equal("S", gengar.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task This_seasons_draft_stats_show_the_season_tier()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var stats = await GetAsync($"/api/draft-stats?season={_currentId}");
        var tiers = stats.GetProperty("pokemon").EnumerateObject()
            .SelectMany(list => list.Value.ValueKind == JsonValueKind.Array ? list.Value.EnumerateArray() : [])
            .Where(e => e.TryGetProperty("name", out var n) && n.GetString() == Gengar)
            .Select(e => e.GetProperty("tier").GetString())
            .Distinct()
            .ToList();
        Assert.Equal(["S"], tiers);
    }

    // ── past seasons ─────────────────────────────────────────────────────

    [Fact]
    public async Task An_edit_never_touches_a_past_season()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();
        (await SetTierAsync(Lapras, "X")).EnsureSuccessStatusCode();

        var past = await PoolTiersAsync(_pastId);
        Assert.Equal(Tier.B, past[Gengar]);
        Assert.Equal(Tier.C, past[Lapras]);
        Assert.Equal(PokedexTier.B, (await PokedexTiersAsync(_pastId))[Gengar]);
    }

    [Fact]
    public async Task An_edit_in_a_past_season_changes_that_season_only()
    {
        await ClearPastPokedexAsync();
        await ListAsync();
        var currentDex = await PokedexTiersAsync(_currentId);
        var res = await SetTierAsync(Lapras, UntieredLabel, season: _pastId);

        res.EnsureSuccessStatusCode();
        Assert.Equal(PokedexTier.Untiered, (await PokedexTiersAsync(_pastId))[Lapras]);
        Assert.DoesNotContain(Lapras, (await PoolTiersAsync(_pastId)).Keys);
        Assert.Equal(currentDex, await PokedexTiersAsync(_currentId));
        Assert.Equal(Tier.B, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task An_edit_in_a_past_season_shows_in_the_newer_seasons_tier_shifts()
    {
        await ClearPastPokedexAsync();
        (await SetTierAsync(Lapras, UntieredLabel, season: _pastId)).EnsureSuccessStatusCode();

        var shifts = (await GetAsync($"/api/tier-shifts?season={_currentId}")).GetProperty("shifts").EnumerateArray();
        var lapras = shifts.Single(s => s.GetProperty("name").GetString() == Lapras);
        Assert.Equal(TierShifts.Added, lapras.GetProperty("change").GetString());
        var past = (await GetAsync($"/api/tier-shifts?season={_pastId}")).GetProperty("shifts").EnumerateArray();
        Assert.DoesNotContain(past, s => s.GetProperty("name").GetString() == Lapras);
    }

    [Fact]
    public async Task An_edit_naming_another_season_than_the_rows_is_refused()
    {
        var pastRow = await WithDbAsync(db => db.Pokedex.SingleAsync(p => p.LeagueId == _pastId && p.Name == Gengar));
        var client = await AdminAsync();

        var res = await client.PutAsJsonAsync($"/api/admin/pokedex/{pastRow.Id}", new { tier = "S" });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal(PokedexTier.B, (await PokedexTiersAsync(_pastId))[Gengar]);
        Assert.Equal(Tier.B, (await PoolTiersAsync(_pastId))[Gengar]);
    }

    [Fact]
    public async Task The_listing_is_the_current_season_by_default()
    {
        var rows = await ListAsync();
        var currentIds = await WithDbAsync(db => db.Pokedex.Where(p => p.LeagueId == _currentId).Select(p => p.Id).ToListAsync());

        Assert.All(rows, r => Assert.Contains(r.GetProperty("id").GetInt32(), currentIds));
    }

    [Fact]
    public async Task A_past_seasons_listing_is_its_own()
    {
        var rows = await ListAsync(_pastId);
        var pastIds = await WithDbAsync(db => db.Pokedex.Where(p => p.LeagueId == _pastId).Select(p => p.Id).ToListAsync());

        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Contains(r.GetProperty("id").GetInt32(), pastIds));
    }

    [Fact]
    public async Task A_past_season_without_a_pokedex_seeds_it_from_its_own_pool_never_the_sheet()
    {
        await ClearPastPokedexAsync();
        var poolBefore = await PoolTiersAsync(_pastId);

        var rows = await ListAsync(_pastId);

        Assert.Equal(
            poolBefore.Keys.Order(),
            rows.Select(r => r.GetProperty("name").GetString()!).Order());
        Assert.Equal("C", Row(rows, Lapras).GetProperty("tier").GetString());
        Assert.Equal(poolBefore, await PoolTiersAsync(_pastId));
    }

    [Fact]
    public async Task An_unknown_season_lists_nothing()
    {
        var client = await AdminAsync();

        var res = await client.GetAsync($"/api/admin/pokedex?season={UnknownSeason}");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task An_imported_past_season_lists_frozen_and_refuses_edits()
    {
        await ClearPastPokedexAsync();
        await WithDbAsync(db => db.Leagues.Where(l => l.Id == _pastId).ExecuteUpdateAsync(s => s.SetProperty(l => l.Imported, true)));

        var rows = await ListAsync(_pastId);
        var res = await SetTierAsync(Lapras, "S", season: _pastId);

        Assert.All(rows, r => Assert.True(r.GetProperty("frozen").GetBoolean()));
        Assert.False(Row(await ListAsync(), Lapras).GetProperty("frozen").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal(Tier.C, (await PoolTiersAsync(_pastId))[Lapras]);
    }

    [Fact]
    public async Task A_past_seasons_stats_keep_its_own_tier()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var rows = await GetAsync($"/api/stats?season={_pastId}");
        var gengar = rows.EnumerateArray().Single(r => r.GetProperty("pokemon").GetString() == Gengar);
        Assert.Equal("B", gengar.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task A_past_seasons_draft_stats_keep_its_own_tier()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var stats = await GetAsync($"/api/draft-stats?season={_pastId}");
        var tiers = stats.GetProperty("pokemon").EnumerateObject()
            .SelectMany(list => list.Value.ValueKind == JsonValueKind.Array ? list.Value.EnumerateArray() : [])
            .Where(e => e.TryGetProperty("name", out var n) && n.GetString() == Gengar)
            .Select(e => e.GetProperty("tier").GetString())
            .Distinct()
            .ToList();
        Assert.Equal(["B"], tiers);
    }

    [Fact]
    public async Task Every_season_together_shows_the_edited_tier_as_the_most_recent()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var rows = await GetAsync($"/api/stats?season={AllSeasons}");
        Assert.All(
            rows.EnumerateArray().Where(r => r.GetProperty("pokemon").GetString() == Gengar),
            r => Assert.Equal("S", r.GetProperty("currentTier").GetString()));
    }

    [Fact]
    public async Task The_random_pool_takes_the_edited_tier()
    {
        (await SetTierAsync(Gengar, "S")).EnsureSuccessStatusCode();

        var mons = (await _factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/showdown/random-pool"))
            .GetProperty("mons").EnumerateArray();
        Assert.Equal("S", mons.Single(m => m.GetProperty("name").GetString() == Gengar).GetProperty("tier").GetString());
    }

    [Fact]
    public async Task An_imported_current_season_is_frozen()
    {
        await ListAsync();
        await WithDbAsync(db => db.Leagues.Where(l => l.Id == _currentId).ExecuteUpdateAsync(s => s.SetProperty(l => l.Imported, true)));

        var res = await SetTierAsync(Lapras, "S");

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal(Tier.B, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task Syncing_an_imported_season_changes_nothing()
    {
        await WithDbAsync(db => db.Leagues.Where(l => l.Id == _pastId).ExecuteUpdateAsync(s => s.SetProperty(l => l.Imported, true)));
        var before = await PoolTiersAsync(_pastId);

        var result = await SyncAsync(_pastId);

        Assert.False(result.Ok);
        Assert.Equal(before, await PoolTiersAsync(_pastId));
        Assert.Single(await PokedexTiersAsync(_pastId));
    }

    // ── the sheet ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_sync_keeps_an_edited_tier()
    {
        (await SetTierAsync(Lapras, "S")).EnsureSuccessStatusCode();

        Assert.True((await SyncAsync(_currentId)).Ok);

        Assert.Equal(PokedexTier.S, (await PokedexTiersAsync(_currentId))[Lapras]);
        Assert.Equal(Tier.S, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task A_sync_keeps_an_edited_ban()
    {
        (await SetTierAsync(Lapras, "X")).EnsureSuccessStatusCode();

        await SyncAsync(_currentId);

        Assert.Equal(PokedexTier.X, (await PokedexTiersAsync(_currentId))[Lapras]);
        Assert.DoesNotContain(Lapras, (await PoolTiersAsync(_currentId)).Keys);
    }

    [Fact]
    public async Task A_sync_ignores_a_retier_in_the_sheet()
    {
        await ListAsync();
        _factory.Sheet = _factory.Sheet.Replace($"150,X,{Mewtwo}", $"150,S,{Mewtwo}");

        await SyncAsync(_currentId);

        Assert.Equal(PokedexTier.X, (await PokedexTiersAsync(_currentId))[Mewtwo]);
        Assert.DoesNotContain(Mewtwo, (await PoolTiersAsync(_currentId)).Keys);
    }

    [Fact]
    public async Task A_sync_still_takes_profile_changes_from_the_sheet()
    {
        (await SetTierAsync(Lapras, "S")).EnsureSuccessStatusCode();
        _factory.Sheet = _factory.Sheet.Replace($"lapras,{LaprasHp}", $"lapras,{ChangedHp}");

        await SyncAsync(_currentId);

        var lapras = await WithDbAsync(db => db.Pokemon.SingleAsync(p => p.LeagueId == _currentId && p.Name == Lapras));
        Assert.Equal(ChangedHp, lapras.Hp);
        Assert.Equal(Tier.S, lapras.Tier);
    }

    [Fact]
    public async Task A_mon_new_to_the_sheet_arrives_untiered_and_out_of_the_pool()
    {
        await ListAsync();
        _factory.Sheet += $"151,S,{Mew},mew,100,1,1,1,1,1,Psychic,,Synchronize,,\n";

        await SyncAsync(_currentId);

        Assert.Equal(PokedexTier.Untiered, (await PokedexTiersAsync(_currentId))[Mew]);
        Assert.DoesNotContain(Mew, (await PoolTiersAsync(_currentId)).Keys);
    }

    [Fact]
    public async Task A_mon_dropped_from_the_sheet_leaves_the_pokedex_and_the_pool()
    {
        await ListAsync();
        _factory.Sheet = string.Join("\n", _factory.Sheet.Split('\n').Where(l => !l.Contains($",{Lapras},")));

        await SyncAsync(_currentId);

        Assert.DoesNotContain(Lapras, (await PokedexTiersAsync(_currentId)).Keys);
        Assert.DoesNotContain(Lapras, (await PoolTiersAsync(_currentId)).Keys);
    }

    [Fact]
    public async Task A_drafted_mon_dropped_from_the_sheet_stays()
    {
        await ListAsync();
        _factory.Sheet = string.Join("\n", _factory.Sheet.Split('\n').Where(l => !l.Contains($",{Gengar},")));

        await SyncAsync(_currentId);

        Assert.Equal(PokedexTier.A, (await PokedexTiersAsync(_currentId))[Gengar]);
        Assert.Equal(Tier.A, (await PoolTiersAsync(_currentId))[Gengar]);
    }

    [Fact]
    public async Task Draft_start_keeps_edited_tiers()
    {
        (await SetTierAsync(Lapras, "S")).EnsureSuccessStatusCode();
        (await SetTierAsync(Pikachu, "Z")).EnsureSuccessStatusCode();
        await WithDbAsync(db => db.Drafts.Where(d => d.Id == _currentDraftId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, DraftState.NotStarted)));
        var client = await AdminAsync();

        await client.PostAsync($"/api/admin/drafts/{_currentDraftId}/start", null);

        Assert.Equal(PokedexTier.S, (await PokedexTiersAsync(_currentId))[Lapras]);
        var pool = await PoolTiersAsync(_currentId);
        Assert.Equal(Tier.S, pool[Lapras]);
        Assert.DoesNotContain(Pikachu, pool.Keys);
    }

    [Fact]
    public async Task A_failed_sheet_read_still_seeds_the_pokedex_from_the_pool()
    {
        _factory.Sheet = "not,a,sheet";

        var rows = await ListAsync();

        Assert.Equal(
            (await PoolTiersAsync(_currentId)).OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value.ToString())),
            rows.Select(r => (r.GetProperty("name").GetString()!, r.GetProperty("tier").GetString()!)).OrderBy(r => r.Item1));
    }

    // ── teambuilder ──────────────────────────────────────────────────────

    [Fact]
    public async Task The_teambuilder_reads_the_current_seasons_tiers_without_signing_in()
    {
        (await SetTierAsync(Lapras, "S")).EnsureSuccessStatusCode();
        (await SetTierAsync(Pikachu, "X")).EnsureSuccessStatusCode();

        var tiers = await _factory.CreateClient().GetFromJsonAsync<Dictionary<string, string>>("/api/showdown/tiers");

        Assert.Equal(
            new Dictionary<string, string>
            {
                ["cloyster"] = "C", ["gengar"] = "A", ["lapras"] = "S", ["mewtwo"] = "X",
                ["pikachu"] = "X", ["rattata"] = "Z", ["slowbro"] = "B",
            },
            tiers);
        Assert.Equal(tiers!.Keys.Order(StringComparer.Ordinal), tiers.Keys);
    }

    [Fact]
    public async Task The_teambuilder_read_never_syncs_a_season_with_no_pokedex_yet()
    {
        var tiers = await _factory.CreateClient().GetFromJsonAsync<Dictionary<string, string>>("/api/showdown/tiers");

        Assert.Empty(tiers!);
        Assert.Empty(await PokedexTiersAsync(_currentId));
    }

    // ── new season ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_new_season_starts_from_the_current_seasons_tiers()
    {
        (await SetTierAsync(Lapras, "S")).EnsureSuccessStatusCode();
        (await SetTierAsync(Mewtwo, "A")).EnsureSuccessStatusCode();

        var created = await WithDbAsync(db => Seasons.CreateNextAsync(db, "Next"));
        var nextId = created.Season!.Id;

        var dex = await PokedexTiersAsync(nextId);
        Assert.Equal(PokedexTier.S, dex[Lapras]);
        Assert.Equal(PokedexTier.A, dex[Mewtwo]);
        Assert.Equal(PokedexTier.Z, dex[Rattata]);
        Assert.Equal(PokedexTier.Untiered, dex[Darkrai]);
        var pool = await PoolTiersAsync(nextId);
        Assert.Equal(Tier.S, pool[Lapras]);
        Assert.Equal(Tier.A, pool[Mewtwo]);
    }

    [Fact]
    public async Task Editing_the_new_season_leaves_the_one_before_alone()
    {
        await ListAsync();
        var created = await WithDbAsync(db => Seasons.CreateNextAsync(db, "Next"));
        var nextId = created.Season!.Id;

        (await SetTierAsync(Lapras, "S")).EnsureSuccessStatusCode();

        Assert.Equal(PokedexTier.S, (await PokedexTiersAsync(nextId))[Lapras]);
        Assert.Equal(PokedexTier.B, (await PokedexTiersAsync(_currentId))[Lapras]);
        Assert.Equal(Tier.B, (await PoolTiersAsync(_currentId))[Lapras]);
    }

    [Fact]
    public async Task Deleting_a_season_removes_its_pokedex()
    {
        await ListAsync();
        var created = await WithDbAsync(db => Seasons.CreateNextAsync(db, "Next"));
        var nextId = created.Season!.Id;

        await WithDbAsync(db => db.Leagues.Where(l => l.Id == nextId).ExecuteDeleteAsync());

        Assert.Empty(await PokedexTiersAsync(nextId));
        Assert.NotEmpty(await PokedexTiersAsync(_currentId));
    }

    private async Task<Dictionary<string, (string? From, string? To, string? Change)?>> PoolShiftsAsync()
    {
        var pool = (await GetAsync("/api/pool")).EnumerateArray();
        return pool.ToDictionary(
            p => p.GetProperty("name").GetString()!,
            p =>
            {
                var shift = p.GetProperty("shift");
                if (shift.ValueKind == JsonValueKind.Null)
                    return ((string?, string?, string?)?)null;
                return (Text(shift, "from"), Text(shift, "to"), Text(shift, "change"));
            });
    }

    private static string? Text(
        JsonElement e,
        string prop) =>
        e.GetProperty(prop).ValueKind == JsonValueKind.Null ? null : e.GetProperty(prop).GetString();

    [Fact]
    public async Task The_current_pool_marks_rises_and_entries_against_the_past_season()
    {
        var shifts = await PoolShiftsAsync();

        Assert.Equal(("B", "A", TierShifts.Up), shifts[Gengar]);
        Assert.Equal(("C", "B", TierShifts.Up), shifts[Lapras]);
        Assert.Null(shifts[Cloyster]);
        Assert.Equal((null, "B", TierShifts.Added), shifts[Slowbro]);
    }

    [Fact]
    public async Task A_drop_in_the_current_season_is_marked_on_its_pool_row()
    {
        (await SetTierAsync(Lapras, "C")).EnsureSuccessStatusCode();
        (await SetTierAsync(Gengar, "C")).EnsureSuccessStatusCode();

        var shifts = await PoolShiftsAsync();

        Assert.Null(shifts[Lapras]);
        Assert.Equal(("B", "C", TierShifts.Down), shifts[Gengar]);
    }

    [Fact]
    public async Task An_unbanned_mon_is_marked_as_added()
    {
        (await SetTierAsync(Mewtwo, "A")).EnsureSuccessStatusCode();

        Assert.Equal((null, "A", TierShifts.Added), (await PoolShiftsAsync())[Mewtwo]);
    }

    [Theory]
    [InlineData("X")]
    [InlineData("Z")]
    [InlineData(UntieredLabel)]
    public async Task A_mon_moved_out_of_S_to_C_has_no_pool_row_and_shows_as_removed(string tier)
    {
        (await SetTierAsync(Lapras, tier)).EnsureSuccessStatusCode();

        Assert.DoesNotContain(Lapras, (await PoolShiftsAsync()).Keys);
        var shifts = (await GetAsync("/api/tier-shifts")).GetProperty("shifts").EnumerateArray();
        var lapras = shifts.Single(s => s.GetProperty("name").GetString() == Lapras);
        Assert.Equal(TierShifts.Removed, lapras.GetProperty("change").GetString());
    }

    [Theory]
    [InlineData("X")]
    [InlineData("Z")]
    [InlineData(UntieredLabel)]
    public async Task A_mon_out_of_the_past_pool_is_marked_as_added_in_the_current_one(string tier)
    {
        await ClearPastPokedexAsync();
        (await SetTierAsync(Cloyster, tier, season: _pastId)).EnsureSuccessStatusCode();

        Assert.Equal((null, "C", TierShifts.Added), (await PoolShiftsAsync())[Cloyster]);
    }
}
