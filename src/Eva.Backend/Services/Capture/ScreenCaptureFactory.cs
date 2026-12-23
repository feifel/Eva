using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture.Windows;

namespace Eva.Backend.Services.Capture;

/// <summary><c>capture</c> configuration: <c>capture:allMonitors</c> (§5.2, default primary only).</summary>
public sealed record CaptureOptions(bool AllMonitors = false)
{
    public static CaptureOptions Bind(IConfiguration configuration) =>
        new(string.Equals(configuration["capture:allMonitors"], "true", StringComparison.OrdinalIgnoreCase));
}

/// <summary>OS-selected <see cref="IScreenCaptureProvider"/>.</summary>
public static class ScreenCaptureFactory
{
    public static IScreenCaptureProvider Create(IConfiguration configuration, ILogger logger)
    {
        if (string.Equals(configuration["capture:e2e:enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("capture:e2e is ON — screenshots are SYNTHETIC images (test seam, not for real use)");
            return new SyntheticScreenCaptureProvider();
        }

        return OperatingSystem.IsWindows()
            ? new WindowsScreenCaptureProvider(logger)
            : new UnavailableScreenCaptureProvider();
    }
}

/// <summary>Platforms without a capture implementation (Linux PipeWire/XFixes is still open, §6.2).</summary>
public sealed class UnavailableScreenCaptureProvider : IScreenCaptureProvider
{
    private const string Reason = "screen capture is not available on this platform yet";

    public bool IsAvailable => false;

    public Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default) =>
        throw new NotSupportedException(Reason);

    public Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default) =>
        throw new NotSupportedException(Reason);

    public Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default) =>
        throw new NotSupportedException(Reason);

    public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default) =>
        throw new NotSupportedException(Reason);

    public ForegroundInfo GetForegroundInfo(CancellationToken ct = default) =>
        new(null, null, null, false, TimeSpan.Zero);
}

/// <summary>Deterministic gradient "screenshot" for tests and the QA harness — never reads the screen.</summary>
public sealed class SyntheticScreenCaptureProvider : IScreenCaptureProvider
{
    public Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default) =>
        Task.FromResult(CaptureImage.Encode(Frame(), maxLongEdge, "window"));

    public Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default) =>
        Task.FromResult(CaptureImage.Encode(Frame(), maxLongEdge, "window"));

    public Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default) =>
        Task.FromResult(CaptureImage.Encode(Frame(), maxLongEdge, "screen"));

    public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default) =>
        Task.FromResult(CaptureImage.Encode(CaptureImage.Crop(Frame(), screenRegion), 1024, "region"));

    public ForegroundInfo GetForegroundInfo(CancellationToken ct = default) =>
        new("Synthetic window", "eva-qa", null, false, TimeSpan.Zero);

    private static RawFrame Frame()
    {
        const int width = 1600, height = 900;
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            pixels[i * 4] = (byte)(i % width * 255 / width);
            pixels[i * 4 + 1] = (byte)(i / width * 255 / height);
            pixels[i * 4 + 2] = 96;
            pixels[i * 4 + 3] = 255;
        }

        return new RawFrame(pixels, width, height);
    }
}
