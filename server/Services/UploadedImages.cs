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
    public const int LossyQuality = 95;
    public const int LosslessEffort = 75;
    public const string BannersFolder = "banners";
    public const string SpritesFolder = "sprites";
    public const string StoredExtension = ".webp";

    private const int ReadChunkBytes = 81920;
    private const int TagBytes = 4;
    private const int SizeBytes = 4;
    private const int ChunkHeaderBytes = TagBytes + SizeBytes;
    private const int RiffHeaderBytes = ChunkHeaderBytes + TagBytes;
    private const string RiffTag = "RIFF";
    private const string WebpTag = "WEBP";
    private const string LosslessTag = "VP8L";
    private const string LossyTag = "VP8 ";
    private const string AlphaTag = "ALPH";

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

    public static Processed Process(byte[] data)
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

        using var decoded = SKBitmap.Decode(codec, new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        if (decoded is null)
            return new(Failure.Undecodable, "The image could not be read.", null);

        using var rotated = ApplyOrigin(decoded, codec.EncodedOrigin);
        var oriented = rotated ?? decoded;
        var options = IsLossless(codec.EncodedFormat, data)
            ? new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, LosslessEffort)
            : new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, LossyQuality);
        using var pixmap = oriented.PeekPixels();
        using var encoded = pixmap?.Encode(options);
        return encoded is null
            ? new(Failure.Undecodable, "The image could not be processed.", null)
            : new(Failure.None, null, encoded.ToArray());
    }

    private static bool IsLossless(SKEncodedImageFormat format, byte[] data) =>
        format == SKEncodedImageFormat.Png
        || (format == SKEncodedImageFormat.Webp && IsLosslessWebp(data));

    private static bool IsLosslessWebp(byte[] data)
    {
        if (data.Length < RiffHeaderBytes
            || !HasTag(data, 0, RiffTag)
            || !HasTag(data, ChunkHeaderBytes, WebpTag))
            return false;

        var offset = RiffHeaderBytes;
        while (offset + ChunkHeaderBytes <= data.Length)
        {
            if (HasTag(data, offset, LosslessTag)) return true;
            if (HasTag(data, offset, LossyTag) || HasTag(data, offset, AlphaTag)) return false;
            var size = BitConverter.ToUInt32(data, offset + TagBytes);
            var next = offset + ChunkHeaderBytes + (long)size + (size & 1);
            if (next > data.Length) return false;
            offset = (int)next;
        }
        return false;
    }

    private static bool HasTag(byte[] data, int offset, string tag)
    {
        if (offset + TagBytes > data.Length) return false;
        for (var i = 0; i < TagBytes; i++)
            if (data[offset + i] != tag[i]) return false;
        return true;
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
