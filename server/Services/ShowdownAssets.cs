using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace DraftLeague.Web.Services;

/// <summary>
/// Serves the pinned Showdown client checkout (battle-server/client) so the replay
/// page loads our copy of its scripts and styles instead of upstream's live CDN,
/// which drifts from our build and goes down. Only the asset types the replay page
/// pulls are served.
/// </summary>
public static class ShowdownAssets
{
    public const string Play = "/ps/play";
    public const string Replay = "/ps/replay";
    public const string Home = "/ps/home";

    private const string CacheControl = "public, max-age=3600";

    private static readonly (string Path, string Dir)[] Sites =
    [
        (Play, "play.pokemonshowdown.com"),
        (Replay, "replay.pokemonshowdown.com"),
        (Home, "pokemonshowdown.com"),
    ];

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".js"] = "text/javascript",
        [".css"] = "text/css",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".eot"] = "application/vnd.ms-fontobject",
    };

    public static void UseShowdownAssets(this WebApplication app)
    {
        var client = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "battle-server", "client"));
        var types = new FileExtensionContentTypeProvider(Types);
        foreach (var (path, dir) in Sites)
        {
            var root = Path.Combine(client, dir);
            if (!Directory.Exists(root)) continue;
            app.UseStaticFiles(new StaticFileOptions
            {
                RequestPath = path,
                FileProvider = new PhysicalFileProvider(root),
                ContentTypeProvider = types,
                OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = CacheControl,
            });
        }
    }
}
