using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace DraftLeague.Web.Tests;

/// <summary>
/// A drafted mon's nickname and sprite: set by the coach whose team drafted it or an
/// admin, shown to everyone on the team page, with uploads handled like banners.
/// </summary>
public class PickCustomsTests : DraftScenarioBase
{
    private const string Owner = "100000000000000011";
    private const string Other = "100000000000000012";
    private const string PngType = "image/png";
    private const string WebpType = "image/webp";
    private const int NicknameMax = 18;
    private const int SourceWidth = 1024;
    private const int SourceHeight = 512;
    private const int PatternPeriod = 4;
    private const byte FaintAlpha = 3;
    private const string Species = "Raichu";
    private const string TinyGif = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    private static string NicknamePath(int pick) => $"/api/picks/{pick}/nickname";
    private static string SpritePath(int pick) => $"/api/picks/{pick}/sprite";
    private static string TeamPath(string coach) => $"/api/players/{coach}/team";

    private string SpriteDir => Path.Combine(Factory.DataDir, "sprites");

    private async Task<int> SeedPickAsync(string coach)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var league = await db.Leagues.Include(l => l.Draft).OrderByDescending(l => l.CreatedAt).FirstAsync();
        var team = new Team { LeagueId = league.Id, Name = coach, CoachId = coach, CoachName = coach };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        var entry = await db.Pokemon.FirstOrDefaultAsync(p => p.LeagueId == league.Id && p.Name == Species)
            ?? new PokemonEntry { LeagueId = league.Id, Name = Species, Tier = Tier.B };
        var pick = new Pick
        {
            DraftId = league.Draft!.Id, TeamId = team.Id, PickNumber = 1, Tier = entry.Tier,
            PokemonEntry = entry,
        };
        db.Picks.Add(pick);
        await db.SaveChangesAsync();
        return pick.Id;
    }

    private static byte[] Encode(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.MediumPurple);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 90).ToArray();
    }

    private static Task<HttpResponseMessage> NameAsync(HttpClient client, int pick, string? nickname) =>
        client.PutAsJsonAsync(NicknamePath(pick), new { nickname });

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, int pick, byte[] bytes, string type = PngType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return client.PutAsync(SpritePath(pick), content);
    }

    private static async Task<JsonElement> MonAsync(HttpClient client, string coach, int pick)
    {
        var team = await client.GetFromJsonAsync<JsonElement>(TeamPath(coach));
        return team.GetProperty("mons").EnumerateArray().Single(m => Int(m, "pickId") == pick);
    }

    private static string FileOf(string url) => url[(url.LastIndexOf('/') + 1)..];

    private async Task<string> UploadedUrlAsync(HttpClient client, int pick, byte[] bytes)
    {
        var res = await UploadAsync(client, pick, bytes);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var url = Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "spriteUrl");
        Assert.NotNull(url);
        return url!;
    }

    // ── nicknames ──────────────────────────────────────────────────────────

    [Fact]
    public async Task The_showdown_roster_carries_each_picks_nickname_for_the_teambuilder()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        async Task<JsonElement> RosterMonAsync() =>
            Assert.Single((await owner.GetFromJsonAsync<JsonElement>($"/api/showdown/roster/{Owner}")).GetProperty("mons").EnumerateArray());

        Assert.Null(Str(await RosterMonAsync(), "nickname"));
        Assert.Equal(HttpStatusCode.OK, (await NameAsync(owner, pick, "Sparky")).StatusCode);

        var mon = await RosterMonAsync();
        Assert.Equal(Species, Str(mon, "name"));
        Assert.Equal("Sparky", Str(mon, "nickname"));
    }

    [Fact]
    public async Task A_mon_with_nothing_set_reports_its_pick_id_and_no_customs()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);

        var mon = await MonAsync(owner, Owner, pick);

        Assert.Equal(Species, Str(mon, "name"));
        Assert.Null(Str(mon, "nickname"));
        Assert.Null(Str(mon, "customSprite"));
    }

    [Fact]
    public async Task The_owner_names_a_mon_and_a_visitor_sees_it_tidied()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var visitor = await Factory.SignedInAsAsync(Other);
        var pick = await SeedPickAsync(Owner);

        var res = await NameAsync(owner, pick, "  Sparky \t Jr\u0007 ");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("Sparky Jr", Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "nickname"));
        var seen = await MonAsync(visitor, Owner, pick);
        Assert.Equal("Sparky Jr", Str(seen, "nickname"));
        Assert.Equal(Species, Str(seen, "name"));
    }

    [Fact]
    public async Task The_owner_names_a_rerolled_out_mon_and_the_team_page_shows_it()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        using (var scope = Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Picks.SingleAsync(p => p.Id == pick);
            row.ReplacedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var res = await NameAsync(owner, pick, "Retired");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var team = await owner.GetFromJsonAsync<JsonElement>(TeamPath(Owner));
        var seen = team.GetProperty("replaced").EnumerateArray().Single(m => Int(m, "pickId") == pick);
        Assert.Equal("Retired", Str(seen, "nickname"));
    }

    [Fact]
    public async Task A_nickname_over_showdowns_limit_is_refused_and_one_at_it_is_kept()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);

        var tooLong = await NameAsync(owner, pick, new string('x', NicknameMax + 1));
        var atLimit = await NameAsync(owner, pick, new string('y', NicknameMax));

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);
        Assert.Equal(new string('y', NicknameMax), Str(await MonAsync(owner, Owner, pick), "nickname"));
    }

    [Fact]
    public async Task Clearing_the_last_custom_removes_the_row()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        await NameAsync(owner, pick, "Sparky");

        var res = await NameAsync(owner, pick, "   ");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Null(Str(await MonAsync(owner, Owner, pick), "nickname"));
        using var scope = Factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().PickCustoms.AnyAsync(c => c.PickId == pick));
    }

    // ── who may edit ───────────────────────────────────────────────────────

    [Fact]
    public async Task Another_coach_cannot_name_or_resprite_a_mon_they_did_not_draft()
    {
        await Factory.SignedInAsAsync(Owner);
        var other = await Factory.SignedInAsAsync(Other);
        var pick = await SeedPickAsync(Owner);

        Assert.Equal(HttpStatusCode.Forbidden, (await NameAsync(other, pick, "Mine now")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(other, pick, Encode(64, 64))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync(SpritePath(pick))).StatusCode);
    }

    [Fact]
    public async Task Signed_out_callers_are_refused()
    {
        var pick = await SeedPickAsync(Owner);
        var anon = Factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await NameAsync(anon, pick, "Nope")).StatusCode);
    }

    [Fact]
    public async Task An_admin_can_edit_any_mon_and_gets_404_for_a_pick_that_does_not_exist()
    {
        await Factory.SignedInAsAsync(Owner);
        var admin = await Factory.SignedInAsAsync("admin", admin: true);
        var pick = await SeedPickAsync(Owner);

        Assert.Equal(HttpStatusCode.OK, (await NameAsync(admin, pick, "Moderated")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await NameAsync(admin, int.MaxValue, "Ghost")).StatusCode);
    }

    // ── sprites ────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_uploaded_sprite_is_a_webp_served_anonymously_with_safe_headers()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);

        var url = await UploadedUrlAsync(owner, pick, Encode(SourceWidth, SourceHeight));

        Assert.Equal(url, Str(await MonAsync(owner, Owner, pick), "customSprite"));
        var anon = Factory.CreateClient();
        var res = await anon.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(WebpType, res.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", res.Headers.GetValues("Content-Security-Policy").Single());
        using var stored = SKBitmap.Decode(await res.Content.ReadAsByteArrayAsync());
        Assert.Equal(SourceWidth, stored.Width);
        Assert.Equal(SourceHeight, stored.Height);
    }

    // Hard one-pixel edges, fully transparent holes and faint pixels: any downscale, resample or lossy
    // re-encode blurs them, so the stored sprite must decode back to the very same pixels.
    private static SKBitmap PixelArt(int width, int height)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.SetPixel(x, y, ((x + y) % PatternPeriod) switch
                {
                    0 => SKColors.Transparent,
                    1 => SKColors.Black,
                    2 => new SKColor((byte)y, (byte)x, (byte)(x ^ y), FaintAlpha),
                    _ => new SKColor((byte)x, (byte)y, (byte)(x ^ y)),
                });
        return bitmap;
    }

    [Fact]
    public async Task An_uploaded_sprite_keeps_its_source_resolution_and_every_pixel()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        using var source = PixelArt(SourceWidth, SourceHeight);
        using var image = SKImage.FromBitmap(source);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);

        var url = await UploadedUrlAsync(owner, pick, png.ToArray());
        var bytes = await Factory.CreateClient().GetByteArrayAsync(url);

        using var codec = SKCodec.Create(new MemoryStream(bytes));
        using var stored = SKBitmap.Decode(codec, new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Assert.Equal(SourceWidth, stored.Width);
        Assert.Equal(SourceHeight, stored.Height);
        for (var y = 0; y < SourceHeight; y++)
            for (var x = 0; x < SourceWidth; x++)
            {
                var want = source.GetPixel(x, y);
                var got = stored.GetPixel(x, y);
                if (want.Alpha == 0)
                    Assert.True(got.Alpha == 0, $"({x},{y}) {got}");
                else
                    Assert.True(want == got, $"({x},{y}) wanted {want}, got {got}");
            }
    }

    [Fact]
    public async Task A_file_that_is_not_png_jpeg_or_webp_is_refused_whatever_it_claims()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        var svg = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await UploadAsync(owner, pick, svg)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await UploadAsync(owner, pick, Convert.FromBase64String(TinyGif))).StatusCode);
        Assert.Null(Str(await MonAsync(owner, Owner, pick), "customSprite"));
    }

    [Fact]
    public async Task Replacing_then_resetting_a_sprite_deletes_each_old_file_and_keeps_the_nickname()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        await NameAsync(owner, pick, "Sparky");

        var first = await UploadedUrlAsync(owner, pick, Encode(64, 64));
        var second = await UploadedUrlAsync(owner, pick, Encode(96, 96));

        Assert.NotEqual(first, second);
        Assert.False(File.Exists(Path.Combine(SpriteDir, FileOf(first))));
        Assert.True(File.Exists(Path.Combine(SpriteDir, FileOf(second))));

        var reset = await owner.DeleteAsync(SpritePath(pick));

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.False(File.Exists(Path.Combine(SpriteDir, FileOf(second))));
        var mon = await MonAsync(owner, Owner, pick);
        Assert.Null(Str(mon, "customSprite"));
        Assert.Equal("Sparky", Str(mon, "nickname"));
    }

    [Fact]
    public async Task Sprite_file_names_outside_the_stored_pattern_are_not_served()
    {
        var anon = Factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/api/sprites/..%2Fappsettings.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/api/sprites/0123456789abcdef0123456789abcdef.png")).StatusCode);
    }

    [Fact]
    public async Task Deleting_a_pick_takes_its_customs_with_it()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        await NameAsync(owner, pick, "Sparky");

        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Picks.Where(p => p.Id == pick).ExecuteDeleteAsync();

        Assert.False(await db.PickCustoms.AnyAsync(c => c.PickId == pick));
    }

    // ── orphaned files ─────────────────────────────────────────────────────

    [Fact]
    public async Task The_startup_sweep_deletes_only_old_files_no_row_references()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var pick = await SeedPickAsync(Owner);
        var kept = FileOf(await UploadedUrlAsync(owner, pick, Encode(64, 64)));
        var bannerDir = Path.Combine(Factory.DataDir, "banners");
        Directory.CreateDirectory(bannerDir);
        var old = DateTime.UtcNow - StoredImages.OrphanGrace - TimeSpan.FromMinutes(1);
        string Orphan(string folder, DateTime written)
        {
            var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".webp");
            File.WriteAllBytes(path, Encode(8, 8));
            File.SetLastWriteTimeUtc(path, written);
            return path;
        }
        File.SetLastWriteTimeUtc(Path.Combine(SpriteDir, kept), old);
        var oldSprite = Orphan(SpriteDir, old);
        var oldBanner = Orphan(bannerDir, old);
        var freshSprite = Orphan(SpriteDir, DateTime.UtcNow);

        using var scope = Factory.Services.CreateScope();
        await StoredImages.SweepOrphansAsync(
            scope.ServiceProvider.GetRequiredService<AppDbContext>(),
            scope.ServiceProvider.GetRequiredService<IConfiguration>());

        Assert.True(File.Exists(Path.Combine(SpriteDir, kept)));
        Assert.True(File.Exists(freshSprite));
        Assert.False(File.Exists(oldSprite));
        Assert.False(File.Exists(oldBanner));
    }
}
