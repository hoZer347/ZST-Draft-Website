using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// /sprites/pokemon/{slug} serves Showdown's sprites from disk, asking their CDN
/// for each one at most once, against a stub CDN that counts what it was asked.
/// Each app gets its own cache folder, and each test its own pool sprites.
/// </summary>
public class SpriteCacheTests(DraftLeagueFactory factory) : IClassFixture<DraftLeagueFactory>
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
    private static readonly TimeSpan SlowCdn = TimeSpan.FromMilliseconds(300);
    private const int Concurrent = 5;

    private sealed class StubCdn(HttpStatusCode status = HttpStatusCode.OK, TimeSpan delay = default) : HttpMessageHandler
    {
        public readonly ConcurrentDictionary<string, int> Asked = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Asked.AddOrUpdate(Path.GetFileNameWithoutExtension(req.RequestUri!.AbsolutePath), 1, (_, n) => n + 1);
            await Task.Delay(delay, ct);
            return status == HttpStatusCode.OK
                ? new HttpResponseMessage(status) { Content = new ByteArrayContent(Png) }
                : new HttpResponseMessage(status);
        }
    }

    // Runs a callback once, as the next query for a sprite is about to execute.
    private sealed class BeforeSpriteQuery : DbCommandInterceptor
    {
        private Func<Task>? pending;

        public void Arm(Func<Task> callback) => pending = callback;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken ct = default)
        {
            if (command.CommandText.Contains("\"Sprite\""))
            {
                var callback = Interlocked.Exchange(ref pending, null);
                if (callback != null)
                    await callback();
            }
            return result;
        }
    }

    // Answers each CDN path from a table (anything else is a 404) and records every request.
    private sealed class RoutedCdn(Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> routes) : HttpMessageHandler
    {
        public readonly ConcurrentQueue<HttpRequestMessage> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Requests.Enqueue(req);
            return Task.FromResult(routes.TryGetValue(req.RequestUri!.AbsolutePath, out var route)
                ? route(req)
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static HttpResponseMessage Image(byte[] bytes, DateTimeOffset lastModified)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.LastModified = lastModified;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static readonly byte[] Gif = [0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 1, 2];
    private static readonly byte[] RedrawnPng = [0x89, 0x50, 0x4E, 0x47, 9, 9, 9];
    private static readonly DateTimeOffset Cached = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset Redrawn = new(2026, 6, 7, 8, 9, 10, TimeSpan.Zero);

    private static string NewCacheDir(DraftLeagueFactory factory) =>
        Path.Combine(factory.SpriteDir, Guid.NewGuid().ToString("N"));

    private static void Seed(string dir, string file, byte[] bytes)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, file);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, Cached.UtcDateTime);
    }

    private WebApplicationFactory<Program> With(StubCdn cdn, bool warm = false, BeforeSpriteQuery? interceptor = null) =>
        With((HttpMessageHandler)cdn, NewCacheDir(factory), warm, interceptor);

    private WebApplicationFactory<Program> With(
        HttpMessageHandler cdn,
        string cacheDir,
        bool warm = false,
        BeforeSpriteQuery? interceptor = null
    ) =>
        factory.WithWebHostBuilder(b =>
        {
            b.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sprites:Warm"] = warm.ToString(),
                ["Sprites:CacheDir"] = cacheDir,
            }));
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient(SpriteCache.Client).ConfigurePrimaryHttpMessageHandler(() => cdn);
                if (interceptor != null)
                    s.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(interceptor));
            });
        });

    private static async Task AddToPoolAsync(WebApplicationFactory<Program> app, params string[] sprites)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var leagueId = await db.Leagues.Select(l => l.Id).FirstAsync();
        db.Pokemon.AddRange(sprites.Select(s => new PokemonEntry { LeagueId = leagueId, Name = s, Sprite = s }));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_sprite_is_fetched_once_then_served_from_disk()
    {
        var cdn = new StubCdn();
        await using var app = With(cdn);
        await AddToPoolAsync(app, "test-once");
        var client = app.CreateClient();

        foreach (var _ in new[] { 1, 2 })
        {
            var res = await client.GetAsync("/sprites/pokemon/test-once");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("image/png", res.Content.Headers.ContentType?.MediaType);
            Assert.NotNull(res.Headers.CacheControl?.MaxAge);
            Assert.Equal(Png, await res.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal(1, cdn.Asked["test-once"]);
        Assert.True(app.Services.GetRequiredService<SpriteCache>().PathOf("test-once") != null);
    }

    [Fact]
    public async Task A_sprite_Showdown_lacks_is_a_404_asked_for_once()
    {
        var cdn = new StubCdn(HttpStatusCode.NotFound);
        await using var app = With(cdn);
        await AddToPoolAsync(app, "test-missing");
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/sprites/pokemon/test-missing")).StatusCode);
        var again = await client.GetAsync("/sprites/pokemon/test-missing");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.True(again.Headers.CacheControl?.NoStore);
        Assert.Equal(2, cdn.Asked["test-missing"]);
    }

    [Fact]
    public async Task A_CDN_failure_is_a_502_and_is_retried()
    {
        var cdn = new StubCdn(HttpStatusCode.InternalServerError);
        await using var app = With(cdn);
        await AddToPoolAsync(app, "test-down");
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.BadGateway, (await client.GetAsync("/sprites/pokemon/test-down")).StatusCode);
        var again = await client.GetAsync("/sprites/pokemon/test-down");
        Assert.Equal(HttpStatusCode.BadGateway, again.StatusCode);
        Assert.True(again.Headers.CacheControl?.NoStore);
        Assert.Equal(2, cdn.Asked["test-down"]);
        var dir = app.Services.GetRequiredService<SpriteCache>().Dir;
        Assert.False(Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any());
    }

    [Fact]
    public async Task Concurrent_requests_share_one_fetch()
    {
        var cdn = new StubCdn(delay: SlowCdn);
        await using var app = With(cdn);
        await AddToPoolAsync(app, "test-shared");
        var client = app.CreateClient();

        var all = await Task.WhenAll(Enumerable.Range(0, Concurrent)
            .Select(_ => client.GetAsync("/sprites/pokemon/test-shared")));
        Assert.All(all, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, cdn.Asked["test-shared"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task A_request_whose_pool_check_outlasts_a_fetch_does_not_fetch_again(
        HttpStatusCode status,
        bool onDisk)
    {
        var slug = $"test-late-{(int)status}";
        var cdn = new StubCdn(status);
        var interceptor = new BeforeSpriteQuery();
        await using var app = With(cdn, interceptor: interceptor);
        await AddToPoolAsync(app, slug);
        var cache = app.Services.GetRequiredService<SpriteCache>();

        interceptor.Arm(() => cache.EnsureAsync(slug, CancellationToken.None));
        Assert.Equal(onDisk, await cache.EnsureAsync(slug, CancellationToken.None));
        Assert.Equal(status == HttpStatusCode.OK ? 1 : 2, cdn.Asked[slug]);
    }

    [Fact]
    public async Task A_mega_brings_its_base_form_but_no_other_sprite()
    {
        var cdn = new StubCdn();
        await using var app = With(cdn);
        await AddToPoolAsync(app, "testmon-megax");
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/sprites/pokemon/testmon")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/sprites/pokemon/test-unknown")).StatusCode);
        Assert.Equal(["testmon"], cdn.Asked.Keys);
    }

    [Theory]
    [InlineData("/sprites/pokemon/Pikachu")]
    [InlineData("/sprites/pokemon/..%2F..%2Fappsettings")]
    [InlineData("/sprites/pokemon/a.b")]
    public async Task A_slug_outside_lowercase_letters_digits_and_dashes_is_refused(string url)
    {
        var cdn = new StubCdn();
        await using var app = With(cdn);

        var res = await app.CreateClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.True(res.Headers.CacheControl?.NoStore);
        Assert.Empty(cdn.Asked);
    }

    [Fact]
    public async Task Startup_fills_the_cache_for_every_pool_sprite()
    {
        var cdn = new StubCdn();
        await using var app = With(cdn, warm: true);
        var cache = app.Services.GetRequiredService<SpriteCache>();
        await cache.ExecuteTask!;

        using var scope = app.Services.CreateScope();
        var slugs = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Pokemon
            .Select(p => p.Sprite).Distinct().ToListAsync())
            .Where(s => s != null && SpriteCache.IsSlug(s)).ToList();
        Assert.NotEmpty(slugs);
        Assert.All(slugs, s => Assert.NotNull(cache.PathOf(s!)));
    }

    [Fact]
    public async Task A_mon_with_no_gen5_png_is_served_its_animated_gif()
    {
        var cdn = new RoutedCdn(new()
        {
            ["/sprites/ani/test-gifonly.gif"] = _ => Image(Gif, Redrawn),
        });
        await using var app = With(cdn, NewCacheDir(factory));
        await AddToPoolAsync(app, "test-gifonly");

        var res = await app.CreateClient().GetAsync("/sprites/pokemon/test-gifonly");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("image/gif", res.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Redrawn, res.Content.Headers.LastModified);
        Assert.Equal(Gif, await res.Content.ReadAsByteArrayAsync());
        Assert.Equal(
            ["/sprites/gen5/test-gifonly.png", "/sprites/ani/test-gifonly.gif"],
            cdn.Requests.Select(r => r.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task Warm_revalidates_keeping_unchanged_sprites_and_replacing_redrawn_ones()
    {
        await using (var seeder = With(new StubCdn(), NewCacheDir(factory)))
            await AddToPoolAsync(seeder, "test-unchanged", "test-redrawn", "test-nowpng");
        var dir = NewCacheDir(factory);
        Seed(dir, "test-unchanged.png", Png);
        Seed(dir, "test-redrawn.png", Png);
        Seed(dir, "test-nowpng.gif", Gif);
        var cdn = new RoutedCdn(new()
        {
            ["/sprites/gen5/test-unchanged.png"] = req => req.Headers.IfModifiedSince == Cached
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : Image(RedrawnPng, Redrawn),
            ["/sprites/gen5/test-redrawn.png"] = _ => Image(RedrawnPng, Redrawn),
            ["/sprites/gen5/test-nowpng.png"] = _ => Image(RedrawnPng, Redrawn),
        });

        await using var app = With(cdn, dir, warm: true);
        await app.Services.GetRequiredService<SpriteCache>().ExecuteTask!;

        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(dir, "test-unchanged.png")));
        Assert.Equal(Cached.UtcDateTime, File.GetLastWriteTimeUtc(Path.Combine(dir, "test-unchanged.png")));
        Assert.Equal(RedrawnPng, File.ReadAllBytes(Path.Combine(dir, "test-redrawn.png")));
        Assert.Equal(Redrawn.UtcDateTime, File.GetLastWriteTimeUtc(Path.Combine(dir, "test-redrawn.png")));
        Assert.Equal(RedrawnPng, File.ReadAllBytes(Path.Combine(dir, "test-nowpng.png")));
        Assert.False(File.Exists(Path.Combine(dir, "test-nowpng.gif")));
        Assert.Null(cdn.Requests.Single(r => r.RequestUri!.AbsolutePath == "/sprites/gen5/test-nowpng.png").Headers.IfModifiedSince);
    }

    [Fact]
    public async Task Warm_keeps_a_cached_sprite_Showdown_no_longer_serves()
    {
        await using (var seeder = With(new StubCdn(), NewCacheDir(factory)))
            await AddToPoolAsync(seeder, "test-gone");
        var dir = NewCacheDir(factory);
        Seed(dir, "test-gone.png", Png);

        await using var app = With(new RoutedCdn(new()), dir, warm: true);
        var cache = app.Services.GetRequiredService<SpriteCache>();
        await cache.ExecuteTask!;

        Assert.Equal(Path.Combine(cache.Dir, "test-gone.png"), cache.PathOf("test-gone"));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(dir, "test-gone.png")));
    }
}
