using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

public static class BannersApi
{
    public sealed record BannerDto(string? Title, string? ImageUrl);

    public sealed record TitleRequest(string? Title);

    private const string ImageRoute = "/api/banners/";

    public static BannerDto ToDto(CoachBanner? row) =>
        new(row?.Title, row?.ImageFile is { } file ? ImageRoute + file : null);

    public static void MapBannersApi(this WebApplication app, string? corsPolicy = null)
    {
        var edit = app.MapGroup("/api/players/{discordId}/banner").RequireAuthorization();
        if (corsPolicy is not null) edit.RequireCors(corsPolicy);

        edit.MapPut("/title", async (
            string discordId,
            TitleRequest? body,
            ClaimsPrincipal me,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var denied = await CheckAsync(discordId, me, db, ct);
            if (denied is not null) return denied;

            var (valid, title) = UploadedImages.NormaliseText(body?.Title, UploadedImages.TitleMaxLength);
            if (!valid)
                return Results.BadRequest(new { error = $"The title can be at most {UploadedImages.TitleMaxLength} characters." });

            var row = await db.CoachBanners.FirstOrDefaultAsync(b => b.CoachId == discordId, ct);
            row ??= db.CoachBanners.Add(new CoachBanner { CoachId = discordId }).Entity;
            row.Title = title;
            return Results.Ok(await SaveAsync(db, row, ct));
        });

        edit.MapPut("/image", async (
            string discordId,
            HttpRequest request,
            ClaimsPrincipal me,
            AppDbContext db,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = await CheckAsync(discordId, me, db, ct);
            if (denied is not null) return denied;

            var data = await UploadedImages.ReadBoundedAsync(request.Body, ct);
            if (data is null)
                return Results.Json(
                    new { error = $"The image must be at most {UploadedImages.MaxUploadBytes / (1024 * 1024)} MB." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);

            var processed = UploadedImages.Process(data, UploadedImages.StoredMaxSide);
            if (processed.Failure == UploadedImages.Failure.Unsupported)
                return Results.Json(new { error = processed.Error }, statusCode: StatusCodes.Status415UnsupportedMediaType);
            if (processed.Webp is null)
                return Results.BadRequest(new { error = processed.Error });

            var folder = UploadedImages.FolderFor(config);
            var name = await StoredImages.WriteAsync(folder, processed.Webp, ct);

            var row = await db.CoachBanners.FirstOrDefaultAsync(b => b.CoachId == discordId, ct);
            row ??= db.CoachBanners.Add(new CoachBanner { CoachId = discordId }).Entity;
            var previous = row.ImageFile;
            row.ImageFile = name;
            try
            {
                var dto = await SaveAsync(db, row, ct);
                StoredImages.DeleteQuietly(folder, previous);
                return Results.Ok(dto);
            }
            catch
            {
                StoredImages.DeleteQuietly(folder, name);
                throw;
            }
        });

        edit.MapDelete("/image", async (
            string discordId,
            ClaimsPrincipal me,
            AppDbContext db,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = await CheckAsync(discordId, me, db, ct);
            if (denied is not null) return denied;

            var row = await db.CoachBanners.FirstOrDefaultAsync(b => b.CoachId == discordId, ct);
            if (row is null) return Results.Ok(ToDto(null));
            var previous = row.ImageFile;
            row.ImageFile = null;
            var dto = await SaveAsync(db, row, ct);
            StoredImages.DeleteQuietly(UploadedImages.FolderFor(config), previous);
            return Results.Ok(dto);
        });

        app.MapImageGet(ImageRoute + "{file}", UploadedImages.FolderFor, corsPolicy);
    }

    private static async Task<IResult?> CheckAsync(string discordId, ClaimsPrincipal me, AppDbContext db, CancellationToken ct)
    {
        var self = me.DiscordId() is { } caller && caller == discordId;
        if (!self && !me.IsInRole("admin")) return Results.Forbid();
        if (self) return null;
        var known = await db.Users.AnyAsync(u => u.DiscordId == discordId, ct)
            || await db.Teams.AnyAsync(t => t.CoachId == discordId, ct);
        return known ? null : Results.NotFound();
    }

    private static async Task<BannerDto> SaveAsync(AppDbContext db, CoachBanner row, CancellationToken ct)
    {
        if (row.Title is null && row.ImageFile is null)
        {
            if (db.Entry(row).State == EntityState.Added) db.Entry(row).State = EntityState.Detached;
            else db.CoachBanners.Remove(row);
            await db.SaveChangesAsync(ct);
            return ToDto(null);
        }
        await db.SaveChangesAsync(ct);
        return ToDto(row);
    }
}
