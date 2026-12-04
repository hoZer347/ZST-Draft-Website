using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using DraftLeague.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Showdown's gen-5 sprites, kept on disk (Sprites:CacheDir, default sprite-cache/
/// beside the server) and fetched from their CDN once each, since a cold sprite there
/// can take 20s. At startup it fills the cache for the whole pool (Sprites:Warm).
/// Only pool sprites and their megas' base forms are fetched, so the public route
/// can't be used to crawl Showdown through us. A sprite Showdown lacks is
/// remembered as missing until restart.
/// </summary>
public partial class SpriteCache(
    IHttpClientFactory http, IServiceScopeFactory scopes, IConfiguration config,
    IWebHostEnvironment env, ILogger<SpriteCache> log) : BackgroundService
{
    public const string Client = "sprites";
    private const string DefaultUpstream = "https://play.pokemonshowdown.com/sprites/gen5/";
    private const int WarmParallelism = 4;
    private static readonly string[] MegaSuffixes = ["-mega", "-megax", "-megay", "-megaz"];

    private readonly string dir = Path.GetFullPath(
        config["Sprites:CacheDir"] ?? Path.Combine(env.ContentRootPath, "sprite-cache"));
    private readonly string upstream = config["Sprites:Upstream"] ?? DefaultUpstream;
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> inFlight = new();
    private readonly ConcurrentDictionary<string, byte> missing = new();

    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex SlugPattern();

    public static bool IsSlug(string slug) => SlugPattern().IsMatch(slug);

    public string PathOf(string slug) => Path.Combine(dir, slug + ".png");

    /// <summary>True once the sprite is on disk, false when Showdown has none.</summary>
    public async Task<bool> EnsureAsync(string slug, CancellationToken ct)
    {
        if (File.Exists(PathOf(slug))) return true;
        if (missing.ContainsKey(slug)) return false;
        if (!await InPoolAsync(slug, ct)) return false;
        var fetch = inFlight.GetOrAdd(slug, s => new Lazy<Task<bool>>(() => FetchAsync(s)));
        return await fetch.Value.WaitAsync(ct);
    }

    // A pool sprite, or the base form a mega's icon falls back to (web/sprite.js baseGen5Slug).
    private async Task<bool> InPoolAsync(string slug, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        string[] forms = [slug, .. MegaSuffixes.Select(m => slug + m)];
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Pokemon
            .AnyAsync(p => p.Sprite != null && forms.Contains(p.Sprite), ct);
    }

    private async Task<bool> FetchAsync(string slug)
    {
        try
        {
            // A caller that checked before the last fetch finished gets here after it.
            if (File.Exists(PathOf(slug))) return true;
            if (missing.ContainsKey(slug)) return false;
            using var res = await http.CreateClient(Client).GetAsync(upstream + slug + ".png");
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                missing[slug] = 0;
                return false;
            }
            res.EnsureSuccessStatusCode();
            Directory.CreateDirectory(dir);
            var tmp = $"{PathOf(slug)}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var file = File.Create(tmp))
                    await res.Content.CopyToAsync(file);
                File.Move(tmp, PathOf(slug), overwrite: true);
            }
            catch
            {
                File.Delete(tmp);
                throw;
            }
            return true;
        }
        finally
        {
            inFlight.TryRemove(slug, out _);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!config.GetValue("Sprites:Warm", true)) return;
        List<string> slugs;
        using (var scope = scopes.CreateScope())
        {
            var sprites = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Pokemon
                .Select(p => p.Sprite).Distinct().ToListAsync(ct);
            slugs = sprites.Where(s => s != null && IsSlug(s)).Select(s => s!).ToList();
        }
        await Parallel.ForEachAsync(slugs, new ParallelOptions { MaxDegreeOfParallelism = WarmParallelism, CancellationToken = ct },
            async (slug, token) =>
            {
                try { await EnsureAsync(slug, token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    log.LogWarning(ex, "Sprite warm failed for {Slug}", slug);
                }
            });
    }
}
