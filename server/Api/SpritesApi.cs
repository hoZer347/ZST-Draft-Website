using DraftLeague.Web.Services;

namespace DraftLeague.Web.Api;

/// <summary>Showdown's Pokemon sprites, served from <see cref="SpriteCache"/>.</summary>
public static class SpritesApi
{
    private const int CacheSeconds = 86400;
    private static readonly string CacheControl = $"public, max-age={CacheSeconds}";
    private const string NoStore = "no-store";

    public static void MapSpritesApi(this WebApplication app)
    {
        app.MapGet("/sprites/pokemon/{slug}", async (
            string slug, SpriteCache sprites, HttpContext ctx, CancellationToken ct) =>
        {
            // Cloudflare would otherwise pin a miss in browsers for hours.
            ctx.Response.Headers.CacheControl = NoStore;
            if (!SpriteCache.IsSlug(slug)) return Results.NotFound();
            try
            {
                if (!await sprites.EnsureAsync(slug, ct)) return Results.NotFound();
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
            ctx.Response.Headers.CacheControl = CacheControl;
            var path = sprites.PathOf(slug);
            if (path == null) return Results.NotFound();
            return Results.File(path, SpriteCache.ContentTypeOf(path), lastModified: File.GetLastWriteTimeUtc(path));
        });
    }
}
