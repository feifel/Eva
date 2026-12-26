using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture.Linux;
using Eva.Backend.Services.Capture.Windows;
using Eva.Backend.Services.Worklog;

namespace Eva.Backend.Services.Capture;

/// <summary><c>capture</c> configuration: <c>capture:allMonitors</c> (§5.2, default primary only).</summary>
public sealed record CaptureOptions(bool AllMonitors = false)
{
    public static CaptureOptions Bind(IConfiguration configuration) =>
        new(string.Equals(configuration["capture:allMonitors"], "true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// "No downscale" sentinel for the user-facing capture endpoints: a screenshot the
    /// user downloads must match the screen resolution (2026-12-26 decision, §16);
    /// <see cref="CaptureImage.Encode"/> never upscales, so this yields native pixels.
    /// The VLM classification paths (idle capture, bullseye ring) keep their own
    /// ≤1024 bound (RAM budget, §16 risk 16).
    /// </summary>
    public const int NativeLongEdge = int.MaxValue;
}

/// <summary>OS-selected <see cref="IScreenCaptureProvider"/>.</summary>
public static class ScreenCaptureFactory
{
    public static IScreenCaptureProvider Create(
        IConfiguration configuration,
        ILogger logger,
        string? sessionType = null)
    {
        if (string.Equals(configuration["capture:e2e:enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("capture:e2e is ON — screenshots are SYNTHETIC images (test seam, not for real use)");
            return new SyntheticScreenCaptureProvider();
        }

        if (OperatingSystem.IsWindows())
            return new WindowsScreenCaptureProvider(logger);

        // Non-Windows: X11 sessions get the real XGetImage root-grab implementation
        // (2026-12-26, §6.2/§16); Wayland/unknown keep the honest "unavailable"
        // provider until the PipeWire ScreenCast portal lands.
        var session = sessionType ?? WorklogSessionType.Detect();
        return string.Equals(session, WorklogSessionType.X11, StringComparison.Ordinal)
            ? new LinuxScreenCaptureProvider(logger)
            : new UnavailableScreenCaptureProvider();
    }
}

/// <summary>
/// Platforms without a capture implementation: Linux Wayland sessions (the PipeWire
/// ScreenCast portal is still open, §6.2) and unknown sessions. Linux/X11 HAS a real
/// implementation since 2026-12-26 (<see cref="LinuxScreenCaptureProvider"/>), so this
/// provider is only registered where no pixel source exists at all.
/// </summary>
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

    public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024) =>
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

    public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024) =>
        Task.FromResult(CaptureImage.Encode(CaptureImage.Crop(Frame(), screenRegion), maxLongEdge, "region"));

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
