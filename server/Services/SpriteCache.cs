using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using DraftLeague.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

/// <summary>
/// Showdown's Pokemon sprites, kept on disk (Sprites:CacheDir, default sprite-cache/
/// beside the server) and fetched from their CDN once each, since a cold sprite there
/// can take 20s. A slug's gen-5 png is preferred, with its animated front gif as the
/// fallback for mons Showdown has no gen-5 art for. A file's mtime is the upstream
/// Last-Modified, and at startup (Sprites:Warm) the whole pool is revalidated against
/// it, so redrawn sprites replace the cached ones and a gif gives way to a gen-5 png
/// once one appears. Only pool sprites and their megas' base forms are fetched, so the
/// public route can't be used to crawl Showdown through us. A sprite Showdown lacks is
/// remembered as missing until the next warm.
/// </summary>
public partial class SpriteCache(
    IHttpClientFactory http, IServiceScopeFactory scopes, IConfiguration config,
    IWebHostEnvironment env, ILogger<SpriteCache> log) : BackgroundService
{
    public const string Client = "sprites";
    private const string DefaultUpstream = "https://play.pokemonshowdown.com/sprites/";
    private const string PngFolder = "gen5/";
    private const string GifFolder = "ani/";
    private const string PngExtension = ".png";
    private const string GifExtension = ".gif";
    private const string PngContentType = "image/png";
    private const string GifContentType = "image/gif";
    private const int WarmParallelism = 4;
    private static readonly string[] MegaSuffixes = ["-mega", "-megax", "-megay", "-megaz"];
    private static readonly string[] Extensions = [PngExtension, GifExtension];

    private readonly string dir = Path.GetFullPath(
        config["Sprites:CacheDir"] ?? Path.Combine(env.ContentRootPath, "sprite-cache"));
    private readonly string upstream = config["Sprites:Upstream"] ?? DefaultUpstream;
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> inFlight = new();
    private readonly ConcurrentDictionary<string, byte> missing = new();

    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex SlugPattern();

    public static bool IsSlug(string slug) => SlugPattern().IsMatch(slug);

    public string Dir => dir;

    /// <summary>The cached file for a slug (png preferred), or null when none is on disk.</summary>
    public string? PathOf(string slug) =>
        Extensions.Select(e => Path.Combine(dir, slug + e)).FirstOrDefault(File.Exists);

    public static string ContentTypeOf(string path) =>
        Path.GetExtension(path) == GifExtension ? GifContentType : PngContentType;

    /// <summary>True once the sprite is on disk, false when Showdown has none.</summary>
    public async Task<bool> EnsureAsync(string slug, CancellationToken ct)
    {
        if (PathOf(slug) != null) return true;
        if (missing.ContainsKey(slug)) return false;
        if (!await InPoolAsync(slug, ct)) return false;
        return await SyncAsync(slug, revalidate: false).WaitAsync(ct);
    }

    private Task<bool> SyncAsync(string slug, bool revalidate) =>
        inFlight.GetOrAdd(slug, s => new Lazy<Task<bool>>(() => FetchAsync(s, revalidate))).Value;

    // A pool sprite, or the base form a mega's icon falls back to (web/sprite.js baseGen5Slug).
    private async Task<bool> InPoolAsync(string slug, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        string[] forms = [slug, .. MegaSuffixes.Select(m => slug + m)];
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Pokemon
            .AnyAsync(p => p.Sprite != null && forms.Contains(p.Sprite), ct);
    }

    private static string UrlPath(string folder, string slug, string extension) => folder + slug + extension;

    private async Task<bool> FetchAsync(string slug, bool revalidate)
    {
        try
        {
            // A caller that checked before the last fetch finished gets here after it.
            var cached = PathOf(slug);
            if (!revalidate)
            {
                if (cached != null) return true;
                if (missing.ContainsKey(slug)) return false;
            }
            foreach (var (folder, extension) in new[] { (PngFolder, PngExtension), (GifFolder, GifExtension) })
            {
                var known = cached != null && Path.GetExtension(cached) == extension ? cached : null;
                using var req = new HttpRequestMessage(HttpMethod.Get, upstream + UrlPath(folder, slug, extension));
                if (known != null)
                    req.Headers.IfModifiedSince = new DateTimeOffset(File.GetLastWriteTimeUtc(known), TimeSpan.Zero);
                using var res = await http.CreateClient(Client).SendAsync(req);
                if (res.StatusCode == HttpStatusCode.NotFound) continue;
                if (res.StatusCode == HttpStatusCode.NotModified) return true;
                res.EnsureSuccessStatusCode();
                await SaveAsync(slug, extension, res);
                return true;
            }
            if (cached != null) return true;
            missing[slug] = 0;
            return false;
        }
        finally
        {
            inFlight.TryRemove(slug, out _);
        }
    }

    private async Task SaveAsync(string slug, string extension, HttpResponseMessage res)
    {
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, slug + extension);
        var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = File.Create(tmp))
                await res.Content.CopyToAsync(file);
            File.SetLastWriteTimeUtc(tmp, (res.Content.Headers.LastModified ?? DateTimeOffset.UtcNow).UtcDateTime);
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            File.Delete(tmp);
            throw;
        }
        foreach (var other in Extensions.Where(e => e != extension))
            File.Delete(Path.Combine(dir, slug + other));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!config.GetValue("Sprites:Warm", true)) return;
        missing.Clear();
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
                try { await SyncAsync(slug, revalidate: true).WaitAsync(token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    log.LogWarning(ex, "Sprite warm failed for {Slug}", slug);
                }
            });
    }
}
