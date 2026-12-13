using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The banner above a team page's roster: one per coach, shown on their team page in
/// every season. Only the coach or an admin may change it, uploads are sniffed, bounded
/// and re-encoded, and the Discord profile sync never touches it.
/// </summary>
public class TeamBannerTests : DraftScenarioBase
{
    private const string Owner = "100000000000000001";
    private const string Other = "100000000000000002";
    private const string PngType = "image/png";
    private const string WebpType = "image/webp";
    private const int WideWidth = 3000;
    private const int WideHeight = 750;
    private const int RiffHeaderBytes = 12;
    private const int FourCcBytes = 4;
    private const int ChunkHeaderBytes = 8;
    private const string LosslessChunk = "VP8L";
    private const string LossyChunk = "VP8 ";
    private const float LosslessEffort = 50;
    private const int TitleMax = 60;
    private const int UploadLimit = 5 * 1024 * 1024;
    private const string TinyGif = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    private static string TitlePath(string coach) => $"/api/players/{coach}/banner/title";
    private static string ImagePath(string coach) => $"/api/players/{coach}/banner/image";
    private static string TeamPath(string coach, int? season = null) =>
        $"/api/players/{coach}/team{(season is null ? "" : $"?season={season}")}";

    private string BannerDir => Path.Combine(Factory.DataDir, "banners");

    private static byte[] Encode(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.OrangeRed);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, 90).ToArray();
    }

    private static Task<HttpResponseMessage> PutTitleAsync(HttpClient client, string coach, string? title) =>
        client.PutAsJsonAsync(TitlePath(coach), new { title });

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, string coach, byte[] bytes, string type = PngType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return client.PutAsync(ImagePath(coach), content);
    }

    private static async Task<JsonElement> BannerAsync(HttpClient client, string coach, int? season = null) =>
        (await client.GetFromJsonAsync<JsonElement>(TeamPath(coach, season))).GetProperty("banner");

    private async Task<string> UploadedUrlAsync(HttpClient client, string coach, byte[] bytes)
    {
        var res = await UploadAsync(client, coach, bytes);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var url = Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "imageUrl");
        Assert.NotNull(url);
        return url!;
    }

    private static string FileOf(string url) => url[(url.LastIndexOf('/') + 1)..];

    // ── title ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_team_with_no_banner_reports_empty_fields_and_the_coach_avatar()
    {
        var visitor = await Factory.SignedInAsAsync(Other);
        await Factory.SignedInAsAsync(Owner);

        var team = await visitor.GetFromJsonAsync<JsonElement>(TeamPath(Owner));

        Assert.Null(Str(team.GetProperty("banner"), "title"));
        Assert.Null(Str(team.GetProperty("banner"), "imageUrl"));
        Assert.NotNull(Str(team, "avatarUrl"));
    }

    [Fact]
    public async Task The_owner_sets_a_title_that_every_visitor_sees()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var visitor = await Factory.SignedInAsAsync(Other);

        var res = await PutTitleAsync(owner, Owner, "  The   Raccoon\tRaiders \n");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("The Raccoon Raiders", Str(await res.Content.ReadFromJsonAsync<JsonElement>(), "title"));
        Assert.Equal("The Raccoon Raiders", Str(await BannerAsync(visitor, Owner), "title"));
    }

    [Fact]
    public async Task A_title_is_kept_as_text_and_control_characters_are_dropped()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        const string markup = "<img src=x onerror=alert(1)>";

        await PutTitleAsync(owner, Owner, $"{markup}\u0007");

        Assert.Equal(markup, Str(await BannerAsync(owner, Owner), "title"));
    }

    [Fact]
    public async Task A_title_over_the_limit_is_refused_and_one_at_the_limit_is_kept()
    {
        var owner = await Factory.SignedInAsAsync(Owner);

        var tooLong = await PutTitleAsync(owner, Owner, new string('x', TitleMax + 1));
        var atLimit = await PutTitleAsync(owner, Owner, new string('y', TitleMax));

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);
        Assert.Equal(new string('y', TitleMax), Str(await BannerAsync(owner, Owner), "title"));
    }

    [Fact]
    public async Task A_blank_title_returns_the_banner_to_its_default()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        await PutTitleAsync(owner, Owner, "Custom");

        var res = await PutTitleAsync(owner, Owner, "   ");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Null(Str(await BannerAsync(owner, Owner), "title"));
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.CoachBanners.AnyAsync(b => b.CoachId == Owner));
    }

    // ── who may write ──────────────────────────────────────────────────────

    [Fact]
    public async Task Another_coach_can_change_nothing_on_your_banner()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var other = await Factory.SignedInAsAsync(Other);
        await PutTitleAsync(owner, Owner, "Mine");
        await UploadedUrlAsync(owner, Owner, Encode(64, 64, SKEncodedImageFormat.Png));

        Assert.Equal(HttpStatusCode.Forbidden, (await PutTitleAsync(other, Owner, "Stolen")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(other, Owner, Encode(64, 64, SKEncodedImageFormat.Png))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync(ImagePath(Owner))).StatusCode);

        var banner = await BannerAsync(other, Owner);
        Assert.Equal("Mine", Str(banner, "title"));
        Assert.NotNull(Str(banner, "imageUrl"));
    }

    [Fact]
    public async Task A_visitor_pass_and_an_anonymous_caller_cannot_write()
    {
        await Factory.SignedInAsAsync(Owner);
        var anonymous = Factory.CreateClient();
        var visitor = Factory.CreateClient();
        var pass = await (await visitor.PostAsync("/api/auth/visitor", null)).Content.ReadFromJsonAsync<JsonElement>();
        visitor.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", pass.GetProperty("accessToken").GetString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await PutTitleAsync(anonymous, Owner, "x")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutTitleAsync(visitor, Owner, "x")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(visitor, Owner, Encode(32, 32, SKEncodedImageFormat.Png))).StatusCode);
    }

    [Fact]
    public async Task An_admin_can_set_and_clear_any_coach_banner()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var admin = await Factory.SignedInAsAsync("admin", admin: true);
        await UploadedUrlAsync(owner, Owner, Encode(64, 64, SKEncodedImageFormat.Png));

        Assert.Equal(HttpStatusCode.OK, (await PutTitleAsync(admin, Owner, "Moderated")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync(ImagePath(Owner))).StatusCode);

        var banner = await BannerAsync(owner, Owner);
        Assert.Equal("Moderated", Str(banner, "title"));
        Assert.Null(Str(banner, "imageUrl"));
    }

    [Fact]
    public async Task An_admin_cannot_create_a_banner_for_a_coach_that_does_not_exist()
    {
        var admin = await Factory.SignedInAsAsync("admin", admin: true);

        Assert.Equal(HttpStatusCode.NotFound, (await PutTitleAsync(admin, "nobody-at-all", "Ghost")).StatusCode);
    }

    // ── images ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_upload_is_re_encoded_as_webp_at_its_source_resolution_and_served_to_anyone()
    {
        var owner = await Factory.SignedInAsAsync(Owner);

        var url = await UploadedUrlAsync(owner, Owner, Encode(WideWidth, WideHeight, SKEncodedImageFormat.Jpeg));
        var res = await Factory.CreateClient().GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(WebpType, res.Content.Headers.ContentType?.MediaType);
        Assert.Contains("nosniff", res.Headers.GetValues("X-Content-Type-Options"));
        Assert.True(res.Headers.CacheControl?.MaxAge > TimeSpan.Zero);
        var bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WEBP", Encoding.ASCII.GetString(bytes, 8, 4));
        using var stored = SKBitmap.Decode(bytes);
        Assert.Equal(WideWidth, stored.Width);
        Assert.Equal(WideHeight, stored.Height);
    }

    // The fourcc of each top-level chunk in a WebP's RIFF container.
    private static List<string> WebpChunks(byte[] webp)
    {
        var chunks = new List<string>();
        for (var at = RiffHeaderBytes; at + ChunkHeaderBytes <= webp.Length;)
        {
            chunks.Add(Encoding.ASCII.GetString(webp, at, FourCcBytes));
            var size = BitConverter.ToInt32(webp, at + FourCcBytes);
            at += ChunkHeaderBytes + size + (size & 1);
        }
        return chunks;
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Png, LosslessChunk)]
    [InlineData(SKEncodedImageFormat.Jpeg, LossyChunk)]
    public async Task A_lossless_upload_is_stored_lossless_and_a_lossy_one_lossy(SKEncodedImageFormat format, string chunk)
    {
        var owner = await Factory.SignedInAsAsync(Owner);

        var url = await UploadedUrlAsync(owner, Owner, Encode(WideWidth, WideHeight, format));
        var bytes = await Factory.CreateClient().GetByteArrayAsync(url);

        Assert.Contains(chunk, WebpChunks(bytes));
    }

    [Fact]
    public async Task A_lossless_webp_upload_stays_lossless()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        using var bitmap = new SKBitmap(WideWidth, WideHeight);
        bitmap.Erase(SKColors.OrangeRed);
        using var pixmap = bitmap.PeekPixels();
        using var webp = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, LosslessEffort));
        Assert.NotNull(webp);
        Assert.Contains(LosslessChunk, WebpChunks(webp.ToArray()));

        var url = await UploadedUrlAsync(owner, Owner, webp.ToArray());
        var bytes = await Factory.CreateClient().GetByteArrayAsync(url);

        Assert.Contains(LosslessChunk, WebpChunks(bytes));
    }

    // A JPEG whose EXIF says "rotate 90 degrees clockwise to view", as phones save portraits.
    private static byte[] RotatedJpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Red);
            using var paint = new SKPaint { Color = SKColors.Blue };
            canvas.DrawRect(width / 2, 0, width - width / 2, height, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 95).ToArray();
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'M', (byte)'M', 0x00, 0x2A, 0, 0, 0, 0x08,
            0x00, 0x01, 0x01, 0x12, 0x00, 0x03, 0, 0, 0, 0x01, 0x00, 0x06, 0, 0,
            0, 0, 0, 0,
        ];
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    [Fact]
    public async Task A_photo_is_stored_upright_and_a_small_one_is_never_scaled_up()
    {
        const int wide = 64;
        const int tall = 32;
        var owner = await Factory.SignedInAsAsync(Owner);

        var url = await UploadedUrlAsync(owner, Owner, RotatedJpeg(wide, tall));
        using var stored = SKBitmap.Decode(await Factory.CreateClient().GetByteArrayAsync(url));

        Assert.Equal(tall, stored.Width);
        Assert.Equal(wide, stored.Height);
        var top = stored.GetPixel(tall / 2, wide / 4);
        var bottom = stored.GetPixel(tall / 2, wide * 3 / 4);
        Assert.True(top.Red > top.Blue, $"top {top}");
        Assert.True(bottom.Blue > bottom.Red, $"bottom {bottom}");
    }

    [Fact]
    public async Task The_declared_content_type_is_ignored_in_favour_of_the_bytes()
    {
        var owner = await Factory.SignedInAsAsync(Owner);

        var png = await UploadAsync(owner, Owner, Encode(40, 40, SKEncodedImageFormat.Png), "text/plain");
        var svg = await UploadAsync(owner, Owner,
            Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"));

        Assert.Equal(HttpStatusCode.OK, png.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, svg.StatusCode);
    }

    [Theory]
    [InlineData("svg")]
    [InlineData("gif")]
    [InlineData("html")]
    [InlineData("noise")]
    [InlineData("truncated")]
    [InlineData("empty")]
    public async Task Anything_but_a_whole_png_jpeg_or_webp_is_refused(string kind)
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var png = Encode(64, 64, SKEncodedImageFormat.Png);
        var bytes = kind switch
        {
            "svg" => Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"64\" height=\"64\"/>"),
            "gif" => Convert.FromBase64String(TinyGif),
            "html" => Encoding.UTF8.GetBytes("<!doctype html><script>alert(1)</script>"),
            "noise" => Enumerable.Range(0, 4096).Select(i => (byte)(i * 31)).ToArray(),
            "truncated" => png[..24],
            _ => [],
        };

        var res = await UploadAsync(owner, Owner, bytes, PngType);

        Assert.True(res.StatusCode is HttpStatusCode.UnsupportedMediaType or HttpStatusCode.BadRequest,
            $"{kind} answered {res.StatusCode}");
        Assert.Null(Str(await BannerAsync(owner, Owner), "imageUrl"));
        Assert.Empty(Directory.Exists(BannerDir) ? Directory.GetFiles(BannerDir) : []);
    }

    [Fact]
    public async Task An_upload_over_the_size_limit_is_refused()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var png = Encode(64, 64, SKEncodedImageFormat.Png);
        var padded = new byte[UploadLimit + 1];
        png.CopyTo(padded, 0);

        var res = await UploadAsync(owner, Owner, padded);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.StatusCode);
        Assert.Null(Str(await BannerAsync(owner, Owner), "imageUrl"));
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(8001, 16)]
    [InlineData(16, 8001)]
    public async Task An_image_too_small_or_too_large_in_either_side_is_refused(int width, int height)
    {
        var owner = await Factory.SignedInAsAsync(Owner);

        var res = await UploadAsync(owner, Owner, Encode(width, height, SKEncodedImageFormat.Png));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Replacing_an_image_changes_its_url_and_deletes_the_old_file()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        var first = await UploadedUrlAsync(owner, Owner, Encode(64, 64, SKEncodedImageFormat.Png));

        var second = await UploadedUrlAsync(owner, Owner, Encode(80, 40, SKEncodedImageFormat.Webp));

        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.NotFound, (await Factory.CreateClient().GetAsync(first)).StatusCode);
        Assert.Equal([FileOf(second)], Directory.GetFiles(BannerDir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Removing_an_image_deletes_its_file_and_keeps_the_title()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        await PutTitleAsync(owner, Owner, "Keeps");
        var url = await UploadedUrlAsync(owner, Owner, Encode(64, 64, SKEncodedImageFormat.Png));

        var res = await owner.DeleteAsync(ImagePath(Owner));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Factory.CreateClient().GetAsync(url)).StatusCode);
        Assert.Empty(Directory.GetFiles(BannerDir));
        var banner = await BannerAsync(owner, Owner);
        Assert.Equal("Keeps", Str(banner, "title"));
        Assert.Null(Str(banner, "imageUrl"));
    }

    [Theory]
    [InlineData("..%2F..%2Fappsettings.json")]
    [InlineData("not-a-banner.webp")]
    [InlineData("0123456789abcdef0123456789abcdef.png")]
    [InlineData("0123456789abcdef0123456789abcdef.webp")]
    public async Task Only_stored_banner_files_are_served(string file)
    {
        var res = await Factory.CreateClient().GetAsync($"/api/banners/{file}");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    // ── seasons and the Discord sync ───────────────────────────────────────

    [Fact]
    public async Task The_banner_follows_the_coach_into_past_seasons_and_survives_a_discord_rename()
    {
        var owner = await Factory.SignedInAsAsync(Owner);
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var past = new League { Name = "Past", OwnerId = "owner", CreatedAt = DateTimeOffset.UtcNow.AddYears(-1) };
        db.Leagues.Add(past);
        await db.SaveChangesAsync();
        try
        {
            db.Teams.Add(new Team { LeagueId = past.Id, Name = Owner, CoachId = Owner, CoachName = Owner });
            await db.SaveChangesAsync();
            await PutTitleAsync(owner, Owner, "Forever Raiders");

            await DiscordProfileSync.RenameTeamsAsync(db, Owner, "renamed-coach", CancellationToken.None);

            Assert.Equal("Forever Raiders", Str(await BannerAsync(owner, Owner), "title"));
            Assert.Equal("Forever Raiders", Str(await BannerAsync(owner, Owner, past.Id), "title"));
        }
        finally
        {
            await db.Leagues.Where(l => l.Id == past.Id).ExecuteDeleteAsync();
        }
    }
}
