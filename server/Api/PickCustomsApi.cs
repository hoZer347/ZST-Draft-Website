using System.Security.Claims;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace DraftLeague.Web.Api;

public static class PickCustomsApi
{
    public const string SpriteRoute = "/api/sprites/";

    public sealed record PickCustomDto(string? Nickname, string? SpriteUrl);

    public sealed record NicknameRequest(string? Nickname);

    public static PickCustomDto ToDto(PickCustom? row) =>
        new(row?.Nickname, row?.SpriteFile is { } file ? SpriteRoute + file : null);

    public static void MapPickCustomsApi(this WebApplication app, string? corsPolicy = null)
    {
        var edit = app.MapGroup("/api/picks/{pickId:int}").RequireAuthorization();
        if (corsPolicy is not null) edit.RequireCors(corsPolicy);

        edit.MapPut("/nickname", async (
            int pickId,
            NicknameRequest? body,
            ClaimsPrincipal me,
            AppDbContext db,
            CancellationToken ct) =>
        {
            var denied = await CheckAsync(pickId, me, db, ct);
            if (denied is not null) return denied;

            var (valid, nickname) = UploadedImages.NormaliseText(body?.Nickname, PickCustom.NicknameMaxLength);
            if (!valid)
                return Results.BadRequest(new { error = $"The nickname can be at most {PickCustom.NicknameMaxLength} characters." });

            var row = await FindOrAddAsync(db, pickId, ct);
            row.Nickname = nickname;
            return Results.Ok(await SaveAsync(db, row, ct));
        });

        edit.MapPut("/sprite", async (
            int pickId,
            HttpRequest request,
            ClaimsPrincipal me,
            AppDbContext db,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = await CheckAsync(pickId, me, db, ct);
            if (denied is not null) return denied;

            var data = await UploadedImages.ReadBoundedAsync(request.Body, ct);
            if (data is null)
                return Results.Json(
                    new { error = $"The image must be at most {UploadedImages.MaxUploadBytes / (1024 * 1024)} MB." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);

            var processed = UploadedImages.Process(data, UploadedImages.SpriteStoredMaxSide);
            if (processed.Failure == UploadedImages.Failure.Unsupported)
                return Results.Json(new { error = processed.Error }, statusCode: StatusCodes.Status415UnsupportedMediaType);
            if (processed.Webp is null)
                return Results.BadRequest(new { error = processed.Error });

            var folder = UploadedImages.SpritesFolderFor(config);
            var name = await StoredImages.WriteAsync(folder, processed.Webp, ct);

            var row = await FindOrAddAsync(db, pickId, ct);
            var previous = row.SpriteFile;
            row.SpriteFile = name;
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

        edit.MapDelete("/sprite", async (
            int pickId,
            ClaimsPrincipal me,
            AppDbContext db,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = await CheckAsync(pickId, me, db, ct);
            if (denied is not null) return denied;

            var row = await db.PickCustoms.FirstOrDefaultAsync(c => c.PickId == pickId, ct);
            if (row is null) return Results.Ok(ToDto(null));
            var previous = row.SpriteFile;
            row.SpriteFile = null;
            var dto = await SaveAsync(db, row, ct);
            StoredImages.DeleteQuietly(UploadedImages.SpritesFolderFor(config), previous);
            return Results.Ok(dto);
        });

        app.MapImageGet(SpriteRoute + "{file}", UploadedImages.SpritesFolderFor, corsPolicy);
    }

    private static async Task<IResult?> CheckAsync(int pickId, ClaimsPrincipal me, AppDbContext db, CancellationToken ct)
    {
        var admin = me.IsInRole("admin");
        var coachId = await db.Picks
            .Where(p => p.Id == pickId)
            .Select(p => p.Team.CoachId)
            .FirstOrDefaultAsync(ct);
        if (coachId is null) return admin ? Results.NotFound() : Results.Forbid();
        var owner = me.DiscordId() is { } caller && caller == coachId;
        return owner || admin ? null : Results.Forbid();
    }

    private static async Task<PickCustom> FindOrAddAsync(AppDbContext db, int pickId, CancellationToken ct)
    {
        var row = await db.PickCustoms.FirstOrDefaultAsync(c => c.PickId == pickId, ct);
        return row ?? db.PickCustoms.Add(new PickCustom { PickId = pickId }).Entity;
    }

    private static async Task<PickCustomDto> SaveAsync(AppDbContext db, PickCustom row, CancellationToken ct)
    {
        if (row.Nickname is null && row.SpriteFile is null)
        {
            if (db.Entry(row).State == EntityState.Added) db.Entry(row).State = EntityState.Detached;
            else db.PickCustoms.Remove(row);
            await db.SaveChangesAsync(ct);
            return ToDto(null);
        }
        await db.SaveChangesAsync(ct);
        return ToDto(row);
    }
}
