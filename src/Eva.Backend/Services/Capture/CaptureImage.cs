using System.Runtime.InteropServices;
using Eva.Backend.Abstractions;
using SkiaSharp;

namespace Eva.Backend.Services.Capture;

/// <summary>Raw BGRA pixels (tightly packed) positioned in physical screen coordinates. RAM only.</summary>
public sealed record RawFrame(byte[] Bgra, int Width, int Height, int X = 0, int Y = 0);

/// <summary>The requested region does not overlap any captured screen (a caller error).</summary>
public sealed class RegionOutsideScreenException() : Exception("region lies outside the captured screen");

/// <summary>Platform-neutral pixel work for captures: stitch, crop, downscale, PNG. Nothing touches disk (§6.1).</summary>
public static class CaptureImage
{
    /// <summary>Stitches frames by their screen positions (gaps stay black).</summary>
    public static RawFrame Compose(IReadOnlyList<RawFrame> frames)
    {
        if (frames.Count == 0)
            throw new ArgumentException("no frames to compose", nameof(frames));
        if (frames.Count == 1)
            return frames[0];

        var left = frames.Min(f => f.X);
        var top = frames.Min(f => f.Y);
        var width = frames.Max(f => f.X + f.Width) - left;
        var height = frames.Max(f => f.Y + f.Height) - top;
        var pixels = new byte[checked(width * height * 4)];
        foreach (var f in frames)
        {
            for (var row = 0; row < f.Height; row++)
            {
                Buffer.BlockCopy(f.Bgra, row * f.Width * 4,
                    pixels, ((f.Y - top + row) * width + (f.X - left)) * 4, f.Width * 4);
            }
        }

        return new RawFrame(pixels, width, height, left, top);
    }

    /// <summary>True when the region overlaps the rectangle (touching edges do not count).</summary>
    public static bool Intersects(EvaRectangle region, int x, int y, int width, int height) =>
        region.X < x + width && region.X + region.Width > x
        && region.Y < y + height && region.Y + region.Height > y;

    /// <summary>Crops to <paramref name="region"/> (physical screen coordinates), clamped to the frame.</summary>
    public static RawFrame Crop(RawFrame frame, EvaRectangle region)
    {
        var x0 = Math.Clamp((int)Math.Floor(region.X) - frame.X, 0, frame.Width);
        var y0 = Math.Clamp((int)Math.Floor(region.Y) - frame.Y, 0, frame.Height);
        var x1 = Math.Clamp((int)Math.Ceiling(region.X + region.Width) - frame.X, 0, frame.Width);
        var y1 = Math.Clamp((int)Math.Ceiling(region.Y + region.Height) - frame.Y, 0, frame.Height);
        var (width, height) = (x1 - x0, y1 - y0);
        if (width <= 0 || height <= 0)
            throw new RegionOutsideScreenException();

        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(frame.Bgra, ((y0 + row) * frame.Width + x0) * 4, pixels, row * width * 4, width * 4);

        return new RawFrame(pixels, width, height, frame.X + x0, frame.Y + y0);
    }

    /// <summary>Downscales to <paramref name="maxLongEdge"/> (never upscales) and encodes PNG.</summary>
    public static CaptureResult Encode(RawFrame frame, int maxLongEdge, string source)
    {
        var pinned = GCHandle.Alloc(frame.Bgra, GCHandleType.Pinned);
        try
        {
            return Encode(pinned.AddrOfPinnedObject(), frame.Width * 4, frame.Width, frame.Height, maxLongEdge, source);
        }
        finally
        {
            pinned.Free();
        }
    }

    /// <summary>Same, straight from caller-owned BGRA memory (no managed copy of the full frame).</summary>
    public static CaptureResult Encode(
        nint pixels, int rowBytes, int width, int height, int maxLongEdge, string source)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var longEdge = Math.Max(width, height);
        // maxLongEdge <= 0 = native (never downscaled — 2026-12-26 user directive, §16);
        // positive values downscale, never upscale.
        var scale = maxLongEdge > 0 && longEdge > maxLongEdge ? (double)maxLongEdge / longEdge : 1.0;

        using var bitmap = new SKBitmap();
        bitmap.InstallPixels(info, pixels, rowBytes);
        using var resized = scale < 1.0
            ? bitmap.Resize(
                new SKSizeI(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale))),
                new SKSamplingOptions(SKCubicResampler.CatmullRom))
            : null;
        var (outWidth, outHeight) = (resized?.Width ?? width, resized?.Height ?? height);
        using var image = resized is null ? SKImage.FromPixels(info, pixels, rowBytes) : SKImage.FromBitmap(resized);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return new CaptureResult(data.ToArray(), outWidth, outHeight, DateTimeOffset.UtcNow, source);
    }
}
