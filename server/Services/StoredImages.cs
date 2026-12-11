using System.Text.RegularExpressions;
using DraftLeague.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Services;

public static partial class StoredImages
{
    public static readonly TimeSpan OrphanGrace = TimeSpan.FromHours(1);

    private const string ImageContentType = "image/webp";
    private const string ImmutableCache = "public, max-age=31536000, immutable";
    private const string SandboxPolicy = "default-src 'none'; sandbox";
    private const string TempSuffix = ".tmp";
    private const string StoredPattern = "*" + UploadedImages.StoredExtension;

    [GeneratedRegex("^[0-9a-f]{32}\\.webp$")]
    private static partial Regex FileNamePattern();

    public static async Task<string> WriteAsync(string folder, byte[] webp, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var name = Guid.NewGuid().ToString("N") + UploadedImages.StoredExtension;
        var finalPath = Path.Combine(folder, name);
        var tempPath = finalPath + TempSuffix;
        await File.WriteAllBytesAsync(tempPath, webp, ct);
        File.Move(tempPath, finalPath);
        return name;
    }

    public static void DeleteQuietly(string folder, string? file)
    {
        if (file is null) return;
        try
        {
            File.Delete(Path.Combine(folder, file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static RouteHandlerBuilder MapImageGet(
        this WebApplication app,
        string route,
        Func<IConfiguration, string> folderFor,
        string? corsPolicy)
    {
        var builder = app.MapGet(route, (string file, IConfiguration config, HttpContext http) =>
        {
            if (!FileNamePattern().IsMatch(file)) return Results.NotFound();
            var path = Path.Combine(folderFor(config), file);
            if (!File.Exists(path)) return Results.NotFound();
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = SandboxPolicy;
            http.Response.Headers.CacheControl = ImmutableCache;
            return Results.File(path, ImageContentType);
        }).AllowAnonymous();
        if (corsPolicy is not null) builder.RequireCors(corsPolicy);
        return builder;
    }

    public static async Task SweepOrphansAsync(AppDbContext db, IConfiguration config)
    {
        var banners = await db.CoachBanners
            .Where(b => b.ImageFile != null)
            .Select(b => b.ImageFile!)
            .ToListAsync();
        var sprites = await db.PickCustoms
            .Where(c => c.SpriteFile != null)
            .Select(c => c.SpriteFile!)
            .ToListAsync();
        Sweep(UploadedImages.FolderFor(config), banners);
        Sweep(UploadedImages.SpritesFolderFor(config), sprites);
    }

    private static void Sweep(string folder, IEnumerable<string> referenced)
    {
        if (!Directory.Exists(folder)) return;
        var keep = referenced.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cutoff = DateTime.UtcNow - OrphanGrace;
        foreach (var path in Directory.EnumerateFiles(folder, StoredPattern))
        {
            if (keep.Contains(Path.GetFileName(path))) continue;
            if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
            DeleteQuietly(folder, Path.GetFileName(path));
        }
    }
}
