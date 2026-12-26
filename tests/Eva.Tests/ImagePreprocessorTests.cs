using Eva.Backend.Abstractions;
using Eva.Backend.Services.Vision;
using SkiaSharp;

namespace Eva.Tests;

/// <summary>
/// §5.2 image preprocessing (hermetic — test images are generated in RAM with
/// SkiaSharp, no fixtures, no models): downscale to the long-edge limit, aspect
/// preservation, untouched passthrough at/below the limit, lossless PNG re-encode
/// for oversized inputs, and clear errors on undecodable bytes.
/// </summary>
public sealed class ImagePreprocessorTests
{
    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static (int Width, int Height) Decode(byte[] bytes)
    {
        using var bitmap = SKBitmap.Decode(bytes)
                          ?? throw new InvalidOperationException("test image did not decode");
        return (bitmap.Width, bitmap.Height);
    }

    [Fact]
    public void Prepare_LandscapeOversized_DownscaledTo1024LongEdge()
    {
        var prepared = ImagePreprocessor.Prepare(
            new ImageInput(Png(2000, 500), "image/png"), maxLongEdge: 1024);

        var (width, height) = Decode(prepared.Bytes);
        Assert.Equal(1024, width);   // long edge
        Assert.Equal(256, height);   // aspect preserved (500 * 1024 / 2000)
        Assert.Equal("image/png", prepared.MimeType);
    }

    [Fact]
    public void Prepare_PortraitOversized_DownscaledTo1024LongEdge()
    {
        var prepared = ImagePreprocessor.Prepare(
            new ImageInput(Png(500, 2000), "image/png"), maxLongEdge: 1024);

        var (width, height) = Decode(prepared.Bytes);
        Assert.Equal(1024, height);
        Assert.Equal(256, width);
    }

    [Fact]
    public void Prepare_FullHd_ScalesTo1024x576_WhenDownscaleRequested()
    {
        // Downscaling is opt-in now (maxLongEdge > 0); the native default is covered
        // by Prepare_NativeDefault_* below.
        var prepared = ImagePreprocessor.Prepare(
            new ImageInput(Png(1920, 1080), "image/png"), maxLongEdge: 1024);

        var (width, height) = Decode(prepared.Bytes);
        Assert.Equal(1024, width);
        Assert.Equal(576, height); // 1080 * 1024 / 1920
    }

    [Fact]
    public void Prepare_CustomLimit_RespectsMaxLongEdge()
    {
        var prepared = ImagePreprocessor.Prepare(new ImageInput(Png(2000, 500), "image/png"), maxLongEdge: 512);

        var (width, height) = Decode(prepared.Bytes);
        Assert.Equal(512, width);
        Assert.Equal(128, height);
    }

    [Fact]
    public void Prepare_OversizedJpeg_ReEncodedAsLosslessPng()
    {
        var prepared = ImagePreprocessor.Prepare(
            new ImageInput(Jpeg(1600, 900), "image/jpeg"), maxLongEdge: 1024);

        Assert.Equal("image/png", prepared.MimeType); // re-encode is lossless PNG
        var (width, height) = Decode(prepared.Bytes);
        Assert.Equal(1024, width);
        Assert.Equal(576, height);
    }

    // -- native mode (default since 2026-12-26, §16): screenshots are NEVER downscaled --

    [Fact]
    public void Prepare_NativeDefault_NeverDownscales_BigScreenshot()
    {
        var bytes = Png(3840, 2160); // 4K — the old 1024 default would have shrunk this
        var prepared = ImagePreprocessor.Prepare(new ImageInput(bytes, "image/png"));

        Assert.Same(bytes, prepared.Bytes); // original array, no decode, no re-encode
        Assert.Equal("image/png", prepared.MimeType);
    }

    [Fact]
    public void Prepare_NativeDefault_Jpeg_PassesThroughAsJpeg()
    {
        var bytes = Jpeg(1600, 900);
        var prepared = ImagePreprocessor.Prepare(new ImageInput(bytes, "image/jpeg"));

        Assert.Same(bytes, prepared.Bytes);       // no forced PNG re-encode in native mode
        Assert.Equal("image/jpeg", prepared.MimeType);
    }

    [Fact]
    public void Prepare_NativeDefault_StillProbesDecompressionBomb()
    {
        // The header probe runs in native mode too — a bomb is rejected BEFORE it is
        // forwarded to the model server.
        Assert.Throws<VisionException>(() =>
            ImagePreprocessor.Prepare(
                new ImageInput(Png(100, 100), "image/png"), maxDecodePixels: 5_000));
    }

    [Fact]
    public void Prepare_NegativeLongEdge_ThrowsOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ImagePreprocessor.Prepare(new ImageInput(Png(10, 10), "image/png"), maxLongEdge: -1));
    }

    [Fact]
    public void Prepare_UnderLimit_PassesThroughByteIdentical()
    {
        var bytes = Png(800, 600);
        var prepared = ImagePreprocessor.Prepare(new ImageInput(bytes, "image/png"));

        Assert.Same(bytes, prepared.Bytes);      // original array, no re-encode
        Assert.Equal("image/png", prepared.MimeType);
    }

    [Fact]
    public void Prepare_ExactlyAtLimit_PassesThroughUntouched()
    {
        var bytes = Png(1024, 768);
        var prepared = ImagePreprocessor.Prepare(new ImageInput(bytes, "image/jpeg"));

        Assert.Same(bytes, prepared.Bytes);
        Assert.Equal("image/jpeg", prepared.MimeType); // mime preserved, not forced to png
    }

    [Fact]
    public void Prepare_EmptyBytes_ThrowsVisionException()
    {
        var ex = Assert.Throws<VisionException>(() =>
            ImagePreprocessor.Prepare(new ImageInput([], "image/png")));
        Assert.Contains("empty", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Prepare_Undecodable_ThrowsVisionException()
    {
        // Native mode (default) deliberately does NOT decode — garbage bytes pass
        // through for the model server to reject. The decode validation applies in
        // downscale mode (explicit maxLongEdge > 0).
        var ex = Assert.Throws<VisionException>(() =>
            ImagePreprocessor.Prepare(
                new ImageInput([1, 2, 3], "image/png"), maxLongEdge: 1024));
        Assert.Contains("decode", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Prepare_NullImage_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ImagePreprocessor.Prepare(null!));
    }

    [Fact]
    public void Prepare_TooSmallLongEdge_ThrowsOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ImagePreprocessor.Prepare(new ImageInput(Png(10, 10), "image/png"), maxLongEdge: 8));
    }

    // -- m6 (review round): decompression-bomb guard ------------------------------------

    [Fact]
    public void Prepare_PixelBudgetExceeded_ThrowsVisionException_FromHeaderProbe()
    {
        // A small budget so an ordinary image trips the guard — proves the SKCodec
        // header probe rejects BEFORE any pixel allocation (a full decode of a
        // bomb-sized image would try to allocate gigabytes).
        var ex = Assert.Throws<VisionException>(() =>
            ImagePreprocessor.Prepare(new ImageInput(Png(100, 100), "image/png"), maxDecodePixels: 5_000));
        Assert.Contains("decompression budget", ex.Message);
    }

    [Fact]
    public void Prepare_HugeHeaderBomb_RejectedBeforeFullDecode()
    {
        // A STRUCTURALLY VALID PNG whose IHDR declares 11 000×11 000 (121 MP > the
        // 100 MP default budget; ≈121 MB of decoded RAM) is rejected from the header
        // alone — the bomb never reaches SKBitmap.Decode. (Empirical note: a
        // header-ONLY file with no IDAT/IEND is rejected by SKCodec.Create itself,
        // so the bomb must carry a well-formed, if truncated, IDAT.)
        var bomb = PngStructuralBomb(11_000, 11_000);
        var ex = Assert.Throws<VisionException>(() =>
            ImagePreprocessor.Prepare(new ImageInput(bomb, "image/png")));
        Assert.Contains("decompression budget", ex.Message);
    }

    /// <summary>
    /// A well-formed PNG (signature + IHDR + IDAT + IEND, correct CRCs everywhere)
    /// declaring oversized dimensions with only a minimal zlib payload — a codec that
    /// parses the header first sees the declared width×height; a full decode would
    /// allocate width×height bytes and then fail on the truncated row data.
    /// </summary>
    private static byte[] PngStructuralBomb(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]); // PNG signature

        var ihdr = new byte[13];
        WriteBEUInt32(ihdr, 0, (uint)width);
        WriteBEUInt32(ihdr, 4, (uint)height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 0;  // color type: grayscale (1 byte/px — keeps any pre-decode allocation small)
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WriteChunk(ms, "IHDR", ihdr);

        // Minimal VALID zlib stream (RFC 1950): well-formed IDAT chunk; a decoder
        // only discovers the missing row data during pixel decoding — after the
        // budget probe has already rejected the declared dimensions.
        byte[] idat;
        using (var idatMs = new MemoryStream())
        {
            using (var zlib = new System.IO.Compression.ZLibStream(
                       idatMs, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(new byte[8]);
            }
            idat = idatMs.ToArray();
        }
        WriteChunk(ms, "IDAT", idat);

        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(MemoryStream ms, string type, byte[] data)
    {
        ms.Write(BEUInt32((uint)data.Length));
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        ms.Write(typeBytes);
        ms.Write(data);
        var crcInput = new List<byte>(typeBytes);
        crcInput.AddRange(data);
        ms.Write(BEUInt32(Crc32(crcInput.ToArray()))); // CRC over type + data
    }

    private static void WriteBEUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static byte[] BEUInt32(uint value)
    {
        var bytes = new byte[4];
        WriteBEUInt32(bytes, 0, value);
        return bytes;
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }
}
