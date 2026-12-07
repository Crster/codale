using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;

namespace Codale.Mcp;

/// <summary>A screenshot ready to send: the encoded bytes, its size, and how many screen pixels one image pixel covers.</summary>
public sealed record EncodedImage(byte[] Bytes, string MimeType, int Width, int Height, double Scale)
{
    public McpContent ToContent() => McpContent.FromImage(Bytes, MimeType);
}

/// <summary>
/// The one screenshot rule the computer, phone and browser servers share. Big pictures get dropped
/// or squeezed on the way to the model, and a squeezed picture makes the model's coordinates wrong, so
/// every screenshot is shrunk here to at most <see cref="MaxEdge"/> pixels on its longest side and sent
/// as JPEG. The shrink factor is returned so position tools can map the model's numbers back to the screen.
/// </summary>
public static class ScreenImage
{
    /// <summary>The longest side of any screenshot the model receives.</summary>
    public const int MaxEdge = 1280;

    /// <summary>The largest close-up (zoom) picture; detail matters there, but it must still arrive whole.</summary>
    public const int MaxZoomEdge = 1600;

    public const long JpegQuality = 80;

    public const string JpegMime = "image/jpeg";

    /// <summary>Screen pixels per image pixel for a <paramref name="width"/>×<paramref name="height"/> picture: 1 when it already fits.</summary>
    public static double ScaleFor(int width, int height, int maxEdge = MaxEdge)
    {
        var longest = Math.Max(width, height);
        return longest > maxEdge ? (double)longest / maxEdge : 1;
    }

    /// <summary>The size of a <paramref name="width"/>×<paramref name="height"/> picture after shrinking by <paramref name="scale"/>.</summary>
    public static (int Width, int Height) Scaled(int width, int height, double scale) =>
        (Math.Max(1, (int)Math.Round(width / scale)), Math.Max(1, (int)Math.Round(height / scale)));

    /// <summary>An image pixel back to a screen pixel.</summary>
    public static int ToScreen(int imagePixel, double scale, int origin = 0) => (int)Math.Round(imagePixel * scale) + origin;

    /// <summary>A screen pixel to the image pixel a screenshot shows it at.</summary>
    public static int ToImage(int screenPixel, double scale, int origin = 0) => (int)Math.Round((screenPixel - origin) / scale);

    /// <summary>True when the bytes hold a complete JPEG or PNG (start and end markers present).</summary>
    public static bool IsValid(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            // JPEG: starts with SOI; ends with EOI, possibly followed by padding.
            var tail = bytes[Math.Max(0, bytes.Length - 64)..];
            for (var i = tail.Length - 2; i >= 0; i--)
            {
                if (tail[i] == 0xFF && tail[i + 1] == 0xD9) return true;
            }

            return false;
        }

        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        ReadOnlySpan<byte> iend = [0x49, 0x45, 0x4E, 0x44];
        return bytes.Length > 20 && bytes.StartsWith(png) && bytes[Math.Max(0, bytes.Length - 16)..].IndexOf(iend) >= 0;
    }

    /// <summary>The pixel size stored in a PNG (IHDR) or JPEG (SOFn) header, without decoding the picture.</summary>
    public static bool TryGetSize(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length > 24 && bytes[0] == 0x89 && bytes[1] == 0x50)
        {
            width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            return width > 0 && height > 0;
        }

        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8) return false;
        var i = 2;
        while (i + 9 < bytes.Length)
        {
            if (bytes[i] != 0xFF) { i++; continue; }
            var marker = bytes[i + 1];
            if (marker is 0xD8 or 0x01 || marker is >= 0xD0 and <= 0xD7) { i += 2; continue; }
            var length = (bytes[i + 2] << 8) | bytes[i + 3];
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                height = (bytes[i + 5] << 8) | bytes[i + 6];
                width = (bytes[i + 7] << 8) | bytes[i + 8];
                return width > 0 && height > 0;
            }

            i += 2 + length;
        }

        return false;
    }

    /// <summary>Shrinks the bitmap by <paramref name="scale"/> (1 keeps it) and encodes it as JPEG.</summary>
    [SupportedOSPlatform("windows")]
    public static EncodedImage Encode(Bitmap source, double scale)
    {
        var (w, h) = Scaled(source.Width, source.Height, scale);
        Bitmap? resized = null;
        try
        {
            var image = source;
            if (w != source.Width || h != source.Height)
            {
                resized = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                using var g = Graphics.FromImage(resized);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                using var wrap = new ImageAttributes();
                wrap.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe along the edges
                g.DrawImage(source, new Rectangle(0, 0, w, h), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, wrap);
                image = resized;
            }

            var bytes = Jpeg(image);
            return new EncodedImage(bytes, JpegMime, w, h, (double)source.Width / w);
        }
        finally
        {
            resized?.Dispose();
        }
    }

    /// <summary>Decodes a PNG/JPEG, shrinks it to fit <paramref name="maxEdge"/> (or by an exact <paramref name="scale"/>) and re-encodes it.</summary>
    [SupportedOSPlatform("windows")]
    public static EncodedImage Shrink(byte[] encoded, double? scale = null, int maxEdge = MaxEdge)
    {
        using var ms = new MemoryStream(encoded);
        using var bmp = new Bitmap(ms);
        return Encode(bmp, scale ?? ScaleFor(bmp.Width, bmp.Height, maxEdge));
    }

    /// <summary>
    /// A close-up: the region (in the source's own pixels) at full detail, shrunk only when it is
    /// larger than <paramref name="maxEdge"/>. The region is clipped to the picture.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static EncodedImage Crop(Bitmap source, Rectangle region, int maxEdge = MaxZoomEdge)
    {
        region.Intersect(new Rectangle(0, 0, source.Width, source.Height));
        if (region.Width < 2 || region.Height < 2)
        {
            throw new McpToolException("The zoom area is outside the screenshot. Give x, y, width and height inside the last screenshot.");
        }

        using var part = source.Clone(region, PixelFormat.Format24bppRgb);
        return Encode(part, ScaleFor(part.Width, part.Height, maxEdge));
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Jpeg(Image image)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
        using var ms = new MemoryStream();
        image.Save(ms, codec, parameters);
        return ms.ToArray();
    }

    /// <summary>The line that goes with every screenshot, so the model knows which space its coordinates are in.</summary>
    public static string Describe(string what, EncodedImage image) =>
        $"Screenshot of {what}: {image.Width}x{image.Height}px. Coordinates for position tools are pixels in this image.";
}
