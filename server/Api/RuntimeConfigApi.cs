using System.Text.Encodings.Web;
using System.Text.Json;

namespace DraftLeague.Web.Api;

/// <summary>
/// Per-instance settings the static web/ app cannot know, served as a script that runs after
/// config.js. <c>Showdown:ClientUrl</c> points the Teambuilder at an instance's own battle
/// client; unset, the page keeps config.js's host split.
/// </summary>
public static class RuntimeConfigApi
{
    public const string Route = "/runtime-config.js";
    public const string ClientUrlKey = "Showdown:ClientUrl";
    private const string ScriptType = "text/javascript";
    private const string NoCache = "no-cache, must-revalidate";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.Default };

    public static void MapRuntimeConfigApi(this WebApplication app)
    {
        app.MapGet(Route, (IConfiguration config, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = NoCache;
            return Results.Text(Script(config), ScriptType);
        });
    }

    public static string Script(IConfiguration config) =>
        config[ClientUrlKey] is { Length: > 0 } url
            ? $"window.DRAFT_CONFIG = Object.assign(window.DRAFT_CONFIG || {{}}, {{ teambuilderHost: {JsonSerializer.Serialize(url.TrimEnd('/'), Json)} }});\n"
            : string.Empty;
}
