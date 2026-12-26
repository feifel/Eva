using Eva.Backend.Abstractions;
using SkiaSharp;

namespace Eva.Backend.Services.Vision;

/// <summary>One image ready for transport: bytes + the MIME type they actually encode as.</summary>
public sealed record PreparedImage(byte[] Bytes, string MimeType);

/// <summary>
/// §5.2 image preprocessing: the vision pipeline sends screenshots to the VLM at
/// NATIVE resolution by default (<c>maxLongEdge &lt;= 0</c>, 2026-12-26 user directive
/// §16 — a downscaled screenshot may become unreadable for the model). A positive
/// <c>maxLongEdge</c> downscales to that long edge (the old 1024 default, §8 budget:
/// downscale &lt; 100 ms); the Phase-0 spike measured its golden results on exactly
/// that path.
///
/// Library decision: <b>SkiaSharp</b> (MIT, dotnet/SkiaSharp, stable 4.x line) —
/// SixLabors.ImageSharp was rejected because its Split License requires a paid
/// commercial licence for closed-source use in for-profit organisations and its 4.x
/// line enforces a build-time licence key; SkiaSharp carries no such strings.
///
/// Resampling: SkiaSharp does not expose a Lanczos kernel, so downscaling uses Skia's
/// high-quality <b>CatmullRom cubic</b> resampler (<c>SKCubicResampler.CatmullRom</c>)
/// — the LANCZOS-equivalent on this stack (the Phase-0 spike measured PIL Lanczos3;
/// the two are visually near-identical for screenshot content — noted as a deviation).
///
/// Native-mode inputs pass through UNTOUCHED (original bytes and MIME type — no
/// decode, no re-encode, no quality loss); the decompression-bomb header probe still
/// runs. In downscale mode, inputs at or below the long-edge limit pass through
/// untouched and oversized inputs are resized and re-encoded losslessly as PNG
/// (extraction fidelity matters). Images exist in RAM only (§6.1/§9) — nothing here
/// touches disk.
/// </summary>
public static class ImagePreprocessor
{
    /// <summary>
    /// m6 (review round): decompression-bomb guard — the total pixel budget accepted
    /// for decoding (100 MP ≫ any real screenshot; a 100 000×100 000 "image" is ~40 GB
    /// of decoded RAM). Dimensions are probed via <see cref="SKCodec"/> BEFORE the full
    /// decode, so the budget rejects bombs without allocating pixels.
    /// </summary>
    public const long DefaultMaxDecodePixels = 100_000_000;

    /// <summary>
    /// Prepares <paramref name="image"/> for VLM transport. <c>maxLongEdge &lt;= 0</c>
    /// (the default since 2026-12-26) passes the image through at NATIVE resolution —
    /// never downscaled, because a downscaled screenshot may become unreadable for the
    /// VLM (user directive, §16). A positive <c>maxLongEdge</c> downscales to that long
    /// edge (the old 1024 default). Throws <see cref="VisionException"/> when the bytes
    /// are not a decodable image or when the decoded dimensions would exceed
    /// <paramref name="maxDecodePixels"/> (decompression bomb, m6 — the header probe
    /// runs in native mode too, so a bomb is rejected before it is forwarded).
    /// </summary>
    public static PreparedImage Prepare(
        ImageInput image,
        int maxLongEdge = VisionOptions.DefaultMaxLongEdge,
        long maxDecodePixels = DefaultMaxDecodePixels)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Bytes is null || image.Bytes.Length == 0)
            throw new VisionException("vision image is empty");
        if (maxLongEdge < 0 || (maxLongEdge is > 0 and < VisionOptions.MinMaxLongEdge))
            throw new ArgumentOutOfRangeException(
                nameof(maxLongEdge), $"maxLongEdge must be 0 (native) or >= {VisionOptions.MinMaxLongEdge}");
        if (maxDecodePixels <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDecodePixels), "maxDecodePixels must be positive");

        // m6: probe the dimensions from the header BEFORE allocating the decode buffer —
        // SKBitmap.Decode on a bomb-sized image would try to allocate ~GBs of RAM.
        EnsureWithinPixelBudget(image.Bytes, maxDecodePixels);

        if (maxLongEdge <= 0)
            return new PreparedImage(image.Bytes, NormalizeMimeType(image.MimeType)); // native: no decode, no re-encode

        SKBitmap? decoded;
        try
        {
            decoded = SKBitmap.Decode(image.Bytes);
        }
        catch (Exception ex)
        {
            throw new VisionException("vision image could not be decoded", ex);
        }

        using (decoded)
        {
            if (decoded is null)
                throw new VisionException("vision image could not be decoded (unsupported format)");

            var longEdge = Math.Max(decoded.Width, decoded.Height);
            if (longEdge <= maxLongEdge)
                return new PreparedImage(image.Bytes, NormalizeMimeType(image.MimeType));

            // Long edge > limit → resize preserving aspect ratio, then encode losslessly.
            var scale = (double)maxLongEdge / longEdge;
            var targetWidth = Math.Max(1, (int)Math.Round(decoded.Width * scale, MidpointRounding.AwayFromZero));
            var targetHeight = Math.Max(1, (int)Math.Round(decoded.Height * scale, MidpointRounding.AwayFromZero));

            using var resized = decoded.Resize(
                new SKSizeI(targetWidth, targetHeight),
                new SKSamplingOptions(SKCubicResampler.CatmullRom));

            using var skImage = SKImage.FromBitmap(resized);
            using var encoded = skImage.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
                throw new VisionException("vision image could not be re-encoded");

            return new PreparedImage(encoded.ToArray(), "image/png");
        }
    }

    /// <summary>
    /// Header-only dimension probe (SKCodec): rejects images whose decoded size would
    /// exceed the pixel budget. Undecodable headers fall through to the full decode,
    /// which then raises the canonical "could not be decoded" error.
    /// </summary>
    private static void EnsureWithinPixelBudget(byte[] bytes, long maxDecodePixels)
    {
        try
        {
            // codec declared after data → disposed BEFORE the data it references.
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null)
                return; // unsupported/unknown header — let SKBitmap.Decode report it

            var info = codec.Info;
            if ((long)info.Width * info.Height > maxDecodePixels)
                throw new VisionException(
                    $"vision image exceeds the decompression budget " +
                    $"({info.Width}×{info.Height} > {maxDecodePixels / 1_000_000} MP) — rejected before decode (m6/§9)");
        }
        catch (VisionException)
        {
            throw; // budget rejection — the whole point of the probe
        }
        catch (Exception)
        {
            // probe failed (exotic header, native hiccup) — the full decode below
            // produces the real error.
        }
    }

    private static string NormalizeMimeType(string? mimeType) =>
        string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType.Trim().ToLowerInvariant();
}
