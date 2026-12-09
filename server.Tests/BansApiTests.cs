using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The league's move and item bans. The format sets each entry's default; a season stores
/// only what it flips, edits are admin-only and per season, imported seasons are frozen, the
/// battle server reads the current season's effective lists, and a new season starts from
/// the previous one's.
/// </summary>
public sealed class BansApiTests : IAsyncLifetime
{
    private const string Admin = "bans-admin";
    private const string Coach = "bans-coach";
    private const string Swagger = "swagger";
    private const string Thunderbolt = "thunderbolt";
    private const string FireGem = "firegem";
    private const string Leftovers = "leftovers";
    private const string MoveKind = "move";
    private const string ItemKind = "item";
    private const string RefreshUrl = "http://client.test/tiers/refresh";
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);
    private static readonly TimeSpan PingSettle = TimeSpan.FromSeconds(4);

    private static readonly BanCatalog Catalog = new(
        [new(Swagger, "Swagger", true), new(Thunderbolt, "Thunderbolt", false)],
        [new(FireGem, "Fire Gem", true), new(Leftovers, "Leftovers", false)]);

    private readonly BansFactory _factory = new();
    private int _importedId;
    private int _pastId;
    private int _currentId;

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Leagues.ExecuteDeleteAsync();
        var now = DateTimeOffset.UtcNow;
        var imported = new League { Name = "Imported", OwnerId = "owner", Imported = true, CreatedAt = now - PastSeasonAge * 2 };
        var past = new League { Name = "Past", OwnerId = "owner", CreatedAt = now - PastSeasonAge };
        var current = new League { Name = "Current", OwnerId = "owner", CreatedAt = now };
        db.Leagues.AddRange(imported, past, current);
        await db.SaveChangesAsync();
        (_importedId, _pastId, _currentId) = (imported.Id, past.Id, current.Id);
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    // ── fixtures ─────────────────────────────────────────────────────────

    private static string Season(int? season) => season is null ? "" : $"?season={season}";

    private Task<HttpClient> AdminAsync() => _factory.SignedInAsAsync(Admin, admin: true);

    private async Task<JsonElement> ListAsync(int? season = null, HttpClient? client = null)
    {
        client ??= await AdminAsync();
        return await client.GetFromJsonAsync<JsonElement>($"/api/admin/bans{Season(season)}");
    }

    private async Task<HttpResponseMessage> SetAsync(
        string kind,
        string id,
        bool banned,
        int? season = null,
        HttpClient? client = null)
    {
        client ??= await AdminAsync();
        return await client.PutAsJsonAsync($"/api/admin/bans/{kind}/{id}{Season(season)}", new { banned });
    }

    private static JsonElement Row(
        JsonElement list,
        string key,
        string id) =>
        list.GetProperty(key).EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);

    private static bool Banned(
        JsonElement list,
        string key,
        string id) =>
        Row(list, key, id).GetProperty("banned").GetBoolean();

    private async Task<JsonElement> ShowdownAsync() =>
        await _factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/showdown/bans");

    private static string[] Ids(
        JsonElement showdown,
        string list,
        string key) =>
        showdown.GetProperty(list).GetProperty(key).EnumerateArray().Select(e => e.GetString()!).ToArray();

    private async Task<List<LeagueBan>> StoredAsync(int leagueId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.LeagueBans.AsNoTracking().Where(b => b.LeagueId == leagueId).ToListAsync();
    }

    private static int ItemsJsonSprite(string id)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "items.json")));
        return doc.RootElement.GetProperty(id).GetInt32();
    }

    // ── listing ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_season_with_no_changes_lists_the_format_defaults()
    {
        var list = await ListAsync();

        Assert.Equal([Swagger, Thunderbolt], list.GetProperty("moves").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.True(Banned(list, "moves", Swagger));
        Assert.False(Banned(list, "moves", Thunderbolt));
        Assert.True(Banned(list, "items", FireGem));
        Assert.True(Row(list, "moves", Swagger).GetProperty("defaultBanned").GetBoolean());
        Assert.Equal("Fire Gem", Row(list, "items", FireGem).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Items_carry_their_icon_number()
    {
        var list = await ListAsync();

        Assert.Equal(ItemsJsonSprite(Leftovers), Row(list, "items", Leftovers).GetProperty("sprite").GetInt32());
        Assert.False(Row(list, "moves", Swagger).TryGetProperty("sprite", out _));
    }

    [Fact]
    public async Task Only_a_season_that_is_not_imported_is_editable()
    {
        Assert.True((await ListAsync()).GetProperty("editable").GetBoolean());
        Assert.False((await ListAsync(_importedId)).GetProperty("editable").GetBoolean());
    }

    [Fact]
    public async Task A_coach_may_not_list_the_bans()
    {
        var coach = await _factory.SignedInAsAsync(Coach);
        Assert.Equal(HttpStatusCode.Forbidden, (await coach.GetAsync("/api/admin/bans")).StatusCode);
    }

    [Fact]
    public async Task Listing_needs_a_signed_in_caller()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/admin/bans")).StatusCode);
    }

    [Fact]
    public async Task An_unknown_season_is_not_found()
    {
        var client = await AdminAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/admin/bans?season=999999")).StatusCode);
    }

    // ── editing ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Banning_a_legal_move_sticks_for_that_season_only()
    {
        var res = await SetAsync(MoveKind, Thunderbolt, true);

        res.EnsureSuccessStatusCode();
        var row = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(row.GetProperty("banned").GetBoolean());
        Assert.False(row.GetProperty("defaultBanned").GetBoolean());
        Assert.True(Banned(await ListAsync(), "moves", Thunderbolt));
        Assert.False(Banned(await ListAsync(_pastId), "moves", Thunderbolt));
    }

    [Fact]
    public async Task Editing_a_past_season_leaves_the_current_one_alone()
    {
        (await SetAsync(ItemKind, FireGem, false, _pastId)).EnsureSuccessStatusCode();

        Assert.False(Banned(await ListAsync(_pastId), "items", FireGem));
        Assert.True(Banned(await ListAsync(), "items", FireGem));
    }

    [Fact]
    public async Task Only_entries_that_differ_from_the_default_are_stored()
    {
        (await SetAsync(MoveKind, Swagger, false)).EnsureSuccessStatusCode();
        var flipped = Assert.Single(await StoredAsync(_currentId));
        Assert.Equal((MoveKind, Swagger, false), (flipped.Kind, flipped.ShowdownId, flipped.Banned));

        (await SetAsync(MoveKind, Swagger, true)).EnsureSuccessStatusCode();
        Assert.Empty(await StoredAsync(_currentId));

        (await SetAsync(MoveKind, Thunderbolt, false)).EnsureSuccessStatusCode();
        Assert.Empty(await StoredAsync(_currentId));
    }

    [Fact]
    public async Task Editing_needs_an_admin()
    {
        var coach = await _factory.SignedInAsAsync(Coach);

        Assert.Equal(HttpStatusCode.Forbidden, (await SetAsync(MoveKind, Thunderbolt, true, client: coach)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SetAsync(MoveKind, Thunderbolt, true, client: _factory.CreateClient())).StatusCode);
        Assert.Empty(await StoredAsync(_currentId));
    }

    [Fact]
    public async Task An_imported_season_is_frozen()
    {
        Assert.Equal(HttpStatusCode.Conflict, (await SetAsync(MoveKind, Thunderbolt, true, _importedId)).StatusCode);
        Assert.Empty(await StoredAsync(_importedId));
    }

    [Fact]
    public async Task Unknown_kinds_and_ids_are_refused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await SetAsync("ability", Thunderbolt, true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetAsync(MoveKind, "notamove", true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetAsync(ItemKind, Thunderbolt, true)).StatusCode);
        Assert.Empty(await StoredAsync(_currentId));
    }

    [Fact]
    public async Task An_edit_to_the_current_season_pings_the_teambuilder()
    {
        await Task.Delay(PingSettle);
        var before = _factory.Pings.Count;

        (await SetAsync(MoveKind, Thunderbolt, true)).EnsureSuccessStatusCode();
        await Task.Delay(PingSettle);
        Assert.Equal(before + 1, _factory.Pings.Count);

        (await SetAsync(MoveKind, Thunderbolt, true, _pastId)).EnsureSuccessStatusCode();
        await Task.Delay(PingSettle);
        Assert.Equal(before + 1, _factory.Pings.Count);
    }

    // ── battle server feed ───────────────────────────────────────────────

    [Fact]
    public async Task The_battle_server_reads_the_current_seasons_effective_bans()
    {
        (await SetAsync(MoveKind, Thunderbolt, true)).EnsureSuccessStatusCode();
        (await SetAsync(ItemKind, FireGem, false)).EnsureSuccessStatusCode();
        (await SetAsync(MoveKind, Swagger, false, _pastId)).EnsureSuccessStatusCode();

        var bans = await ShowdownAsync();

        Assert.Equal([Swagger, Thunderbolt], Ids(bans, "banned", "moves"));
        Assert.Empty(Ids(bans, "banned", "items"));
        Assert.Empty(Ids(bans, "unbanned", "moves"));
        Assert.Equal([FireGem], Ids(bans, "unbanned", "items"));
    }

    [Fact]
    public async Task Without_a_catalog_the_bans_are_unavailable()
    {
        _factory.Catalog.Value = null;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _factory.CreateClient().GetAsync("/api/showdown/bans")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await (await AdminAsync()).GetAsync("/api/admin/bans")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SetAsync(MoveKind, Thunderbolt, true)).StatusCode);
    }

    // ── seasons ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_new_season_starts_from_the_previous_seasons_bans()
    {
        (await SetAsync(MoveKind, Thunderbolt, true)).EnsureSuccessStatusCode();
        (await SetAsync(ItemKind, FireGem, false)).EnsureSuccessStatusCode();
        var admin = await AdminAsync();

        var res = await admin.PostAsJsonAsync("/api/admin/seasons", new { name = "Next" });
        res.EnsureSuccessStatusCode();
        var next = (await res.Content.ReadFromJsonAsync<Seasons.Season>())!;

        var list = await ListAsync(next.Id);
        Assert.True(Banned(list, "moves", Thunderbolt));
        Assert.False(Banned(list, "items", FireGem));
        Assert.Equal(2, (await StoredAsync(_currentId)).Count);
    }

    private sealed class FakeCatalog : IBanCatalog
    {
        public BanCatalog? Value { get; set; } = Catalog;

        public Task<BanCatalog?> GetAsync(CancellationToken ct = default) => Task.FromResult(Value);
    }

    private sealed class BansFactory : DraftLeagueFactory
    {
        private readonly PingCounter m_pings = new();

        public FakeCatalog Catalog { get; } = new();

        public PingCounter Pings => m_pings;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration(cfg =>
                cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["Teambuilder:TiersRefreshUrl"] = RefreshUrl }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBanCatalog>();
                services.AddSingleton<IBanCatalog>(Catalog);
                services.AddHttpClient(TeambuilderTiers.Client).ConfigurePrimaryHttpMessageHandler(() => m_pings);
            });
        }
    }

    private sealed class PingCounter : HttpMessageHandler
    {
        private int m_count;

        public int Count => Volatile.Read(ref m_count);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref m_count);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }
}
