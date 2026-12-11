using System.Text;
using SkiaSharp;

namespace DraftLeague.Web.Services;

public static class UploadedImages
{
    public const int TitleMaxLength = 60;
    public const int MaxUploadBytes = 5 * 1024 * 1024;
    public const int MinSide = 16;
    public const int MaxSide = 8000;
    public const long MaxPixels = 40_000_000;
    public const int StoredMaxSide = 1280;
    public const int SpriteStoredMaxSide = 256;
    public const int WebpQuality = 85;
    public const string BannersFolder = "banners";
    public const string SpritesFolder = "sprites";
    public const string StoredExtension = ".webp";

    private const int ReadChunkBytes = 81920;

    public enum Failure
    {
        None,
        Unsupported,
        BadSize,
        Undecodable,
    }

    public sealed record Processed(Failure Failure, string? Error, byte[]? Webp);

    public static string FolderFor(IConfiguration config) =>
        Path.Combine(SeasonHistoryImporter.DataRootFor(config), BannersFolder);

    public static string SpritesFolderFor(IConfiguration config) =>
        Path.Combine(SeasonHistoryImporter.DataRootFor(config), SpritesFolder);

    public static (bool Valid, string? Text) NormaliseText(string? raw, int maxLength)
    {
        if (raw is null) return (true, null);
        var sb = new StringBuilder(raw.Length);
        var pendingSpace = false;
        foreach (var c in raw)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (char.IsControl(c)) continue;
            if (pendingSpace) sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }
        if (sb.Length == 0) return (true, null);
        return sb.Length > maxLength ? (false, null) : (true, sb.ToString());
    }

    /// <summary>Reads at most <see cref="MaxUploadBytes"/>; null when the body is larger.</summary>
    public static async Task<byte[]?> ReadBoundedAsync(Stream body, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[ReadChunkBytes];
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > MaxUploadBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public static Processed Process(byte[] data, int storedMaxSide)
    {
        using var codec = SKCodec.Create(new MemoryStream(data));
        if (codec is null
            || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp))
            return new(Failure.Unsupported, "Only PNG, JPEG or WebP images are accepted.", null);

        var info = codec.Info;
        if (info.Width < MinSide
            || info.Height < MinSide
            || info.Width > MaxSide
            || info.Height > MaxSide
            || (long)info.Width * info.Height > MaxPixels)
            return new(Failure.BadSize, $"The image must be {MinSide} to {MaxSide} pixels on each side.", null);

        using var decoded = SKBitmap.Decode(codec, new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (decoded is null)
            return new(Failure.Undecodable, "The image could not be read.", null);

        using var rotated = ApplyOrigin(decoded, codec.EncodedOrigin);
        var oriented = rotated ?? decoded;
        var scale = Math.Min(1.0, (double)storedMaxSide / Math.Max(oriented.Width, oriented.Height));
        var width = Math.Max(1, (int)Math.Round(oriented.Width * scale));
        var height = Math.Max(1, (int)Math.Round(oriented.Height * scale));

        using var resized = scale < 1.0
            ? oriented.Resize(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKCubicResampler.Mitchell))
            : null;
        if (scale < 1.0 && resized is null)
            return new(Failure.Undecodable, "The image could not be read.", null);

        using var image = SKImage.FromBitmap(resized ?? oriented);
        using var encoded = image.Encode(SKEncodedImageFormat.Webp, WebpQuality);
        return encoded is null
            ? new(Failure.Undecodable, "The image could not be processed.", null)
            : new(Failure.None, null, encoded.ToArray());
    }

    /// <summary>The bitmap turned upright, or null when it already is.</summary>
    private static SKBitmap? ApplyOrigin(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return null;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

        var w = swap ? src.Height : src.Width;
        var h = swap ? src.Width : src.Height;
        var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(OriginMatrix(origin, src.Width, src.Height));
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    private static SKMatrix OriginMatrix(SKEncodedOrigin origin, int w, int h) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };
}
