using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Capture.Windows;

/// <summary>
/// §6.2 Windows capture via Windows.Graphics.Capture, in physical pixels on every monitor.
/// Pixels live in RAM only and are never logged or persisted (§6.1/§9).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsScreenCaptureProvider : IScreenCaptureProvider
{
    private readonly ILogger _log;

    public WindowsScreenCaptureProvider(ILogger? logger = null) => _log = logger ?? NullLogger.Instance;

    public bool IsAvailable => WgcCapture.IsSupported;

    public Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default)
    {
        if (!Win32Desktop.TryGetForeground(out var window, out _, out _))
            throw new InvalidOperationException("there is no foreground window to capture");
        return CaptureWindowAsync(window, maxLongEdge, ct);
    }

    /// <summary>One window by handle (also the seam for tests with their own fixture window).</summary>
    public Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default) =>
        Run(() =>
        {
            if (Win32Desktop.IsMinimized(window))
                throw new InvalidOperationException("the window is minimized");
            return WgcCapture.Grab(window, isMonitor: false,
                (pixels, rowBytes, width, height) =>
                    CaptureImage.Encode(pixels, rowBytes, width, height, maxLongEdge, "window"), ct);
        }, ct);

    public Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default) =>
        Run(() => CaptureImage.Encode(GrabMonitors(allMonitors, ct), maxLongEdge, "screen"), ct);

    public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024) =>
        Run(() =>
        {
            // Grab only the monitors the region touches.
            var frame = Grab(Win32Desktop.Monitors()
                .Where(m => CaptureImage.Intersects(screenRegion, m.X, m.Y, m.Width, m.Height)), ct);
            return CaptureImage.Encode(CaptureImage.Crop(frame, screenRegion), maxLongEdge, "region");
        }, ct);

    public ForegroundInfo GetForegroundInfo(CancellationToken ct = default)
    {
        Win32Desktop.TryGetForeground(out _, out var title, out var process);
        var idle = Win32Desktop.IdleTime() ?? TimeSpan.Zero;
        return new ForegroundInfo(title, process, null, Win32Desktop.IsSessionLocked(), idle);
    }

    private static RawFrame GrabMonitors(bool allMonitors, CancellationToken ct) =>
        Grab(Win32Desktop.Monitors().Where(m => allMonitors || m.Primary), ct);

    private static RawFrame Grab(IEnumerable<MonitorInfo> monitors, CancellationToken ct)
    {
        var frames = monitors
            .Select(m => WgcCapture.Grab(m.Handle, isMonitor: true, Copy, ct) with { X = m.X, Y = m.Y })
            .ToList();
        if (frames.Count == 0)
            throw new RegionOutsideScreenException();
        return CaptureImage.Compose(frames);
    }

    private static RawFrame Copy(nint data, int rowBytes, int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (var row = 0; row < height; row++)
            Marshal.Copy(data + (nint)(row * (long)rowBytes), pixels, row * width * 4, width * 4);
        return new RawFrame(pixels, width, height);
    }

    private Task<CaptureResult> Run(Func<CaptureResult> capture, CancellationToken ct)
    {
        if (!WgcCapture.IsSupported)
            throw new NotSupportedException("screen capture needs Windows 10 2004 or later");

        return Task.Run(() =>
        {
            var result = capture();
            _log.LogDebug("Screen capture {Source}: {Width}x{Height}", result.Source, result.Width, result.Height);
            return result;
        }, ct);
    }
}
