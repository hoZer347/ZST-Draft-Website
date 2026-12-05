using System.Net.Http.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The ping that makes the Teambuilder's client server re-read the site's tiers: a burst of
/// changes sends one POST, a blank URL sends none, and an unreachable server never throws.
/// A tier edit and a new or deleted season (which moves the current season) each send one.
/// </summary>
public sealed class TeambuilderTiersTests
{
    private const string RefreshUrl = "http://client.test/tiers/refresh";
    private const int Burst = 5;
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ShortDebounce = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan AppSettle = TimeSpan.FromSeconds(4);
    private const string Admin = "ping-admin";

    [Fact]
    public async Task A_burst_of_changes_sends_one_ping()
    {
        var handler = new Recorder();
        var tiers = Make(RefreshUrl, handler);

        for (var i = 0; i < Burst; i++) tiers.Request();
        await Task.Delay(Settle);

        var sent = Assert.Single(handler.Sent);
        Assert.Equal((HttpMethod.Post, RefreshUrl), (sent.Method, sent.RequestUri!.ToString()));
    }

    [Fact]
    public async Task A_change_after_the_ping_sends_another()
    {
        var handler = new Recorder();
        var tiers = Make(RefreshUrl, handler);

        tiers.Request();
        await Task.Delay(Settle);
        tiers.Request();
        await Task.Delay(Settle);

        Assert.Equal(2, handler.Sent.Count);
    }

    [Fact]
    public async Task A_blank_url_never_pings()
    {
        var handler = new Recorder();
        var tiers = Make("", handler);

        tiers.Request();
        await Task.Delay(Settle);

        Assert.Empty(handler.Sent);
    }

    [Fact]
    public async Task An_unreachable_client_server_is_shrugged_off()
    {
        var handler = new Recorder { Fail = true };
        var tiers = Make(RefreshUrl, handler);

        tiers.Request();
        await Task.Delay(Settle);
        tiers.Request();
        await Task.Delay(Settle);

        Assert.Equal(2, handler.Sent.Count);
    }

    [Fact]
    public async Task A_tier_edit_pings_the_teambuilder()
    {
        await using var app = new PingFactory();
        var admin = await app.SignedInAsAsync(Admin, admin: true);
        var id = await app.WithDbAsync(async db =>
        {
            var leagueId = (await Seasons.CurrentIdAsync(db))!.Value;
            var entry = new PokedexEntry { LeagueId = leagueId, Name = "Ping Lapras", Tier = PokedexTier.Z, Sprite = "lapras" };
            db.Pokedex.Add(entry);
            await db.SaveChangesAsync();
            return entry.Id;
        });
        await Task.Delay(AppSettle);
        var before = app.Pings.Sent.Count;

        (await admin.PutAsJsonAsync($"/api/admin/pokedex/{id}", new { tier = "X" })).EnsureSuccessStatusCode();
        await Task.Delay(AppSettle);

        Assert.Equal(before + 1, app.Pings.Sent.Count);
    }

    [Fact]
    public async Task A_new_season_and_its_deletion_each_ping_the_teambuilder()
    {
        await using var app = new PingFactory();
        var admin = await app.SignedInAsAsync(Admin, admin: true);
        await Task.Delay(AppSettle);
        var before = app.Pings.Sent.Count;

        var res = await admin.PostAsJsonAsync("/api/admin/seasons", new { name = "Ping Season" });
        res.EnsureSuccessStatusCode();
        var season = await res.Content.ReadFromJsonAsync<Seasons.Season>();
        await Task.Delay(AppSettle);
        Assert.Equal(before + 1, app.Pings.Sent.Count);

        (await admin.DeleteAsync($"/api/admin/seasons/{season!.Id}?confirm={Uri.EscapeDataString("Ping Season")}")).EnsureSuccessStatusCode();
        await Task.Delay(AppSettle);
        Assert.Equal(before + 2, app.Pings.Sent.Count);
    }

    private sealed class PingFactory : DraftLeagueFactory
    {
        public Recorder Pings { get; } = new();

        public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
        {
            using var scope = Services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration(cfg =>
                cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["Teambuilder:TiersRefreshUrl"] = RefreshUrl }));
            builder.ConfigureServices(services =>
                services.AddHttpClient(TeambuilderTiers.Client).ConfigurePrimaryHttpMessageHandler(() => Pings));
        }
    }

    private static TeambuilderTiers Make(string url, Recorder handler)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Teambuilder:TiersRefreshUrl"] = url })
            .Build();
        return new TeambuilderTiers(new Factory(handler), config, NullLogger<TeambuilderTiers>.Instance)
        {
            Debounce = ShortDebounce,
        };
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        private readonly object m_gate = new();
        private readonly List<HttpRequestMessage> m_sent = [];

        public bool Fail { get; init; }

        public IReadOnlyList<HttpRequestMessage> Sent
        {
            get
            {
                lock (m_gate) return m_sent.ToList();
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (m_gate) m_sent.Add(request);
            if (Fail) throw new HttpRequestException("refused");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
        }
    }
}
