namespace Eva.Backend.Abstractions;

/// <summary>Region rectangle in physical pixels (shell-side overlay → backend crop).</summary>
public sealed record EvaRectangle(double X, double Y, double Width, double Height);

/// <summary>A RAM-only screenshot (never persisted unless explicitly attached, §9).</summary>
public sealed record CaptureResult(
    byte[] PngBytes,
    int Width,
    int Height,
    DateTimeOffset CapturedAt,
    string Source);

/// <summary>Stage-0 info without snapshot: title, process, class, idle state (§6.1/§6.2).</summary>
public sealed record ForegroundInfo(
    string? WindowTitle,
    string? ProcessName,
    string? WindowClass,
    bool IsIdle,
    TimeSpan IdleFor);

/// <summary>
/// Screen capture. Two implementations behind this interface, not one:
/// Windows = Windows.Graphics.Capture; Linux/X11 = root-window XGetImage grab
/// (since 2026-12-26; per-window = root grab + crop); Linux/Wayland = PipeWire
/// ScreenCast portal — still open, the factory registers an "unavailable" provider
/// on Wayland/unknown sessions.
/// </summary>
public interface IScreenCaptureProvider
{
    /// <summary>False when this platform cannot capture (UI says so before showing an overlay).</summary>
    bool IsAvailable => true;

    /// <summary>Snapshot, downscaled to maxLongEdge (default 1024). Image lives in RAM only.</summary>
    Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default);

    /// <summary>One window by its opaque platform handle (from <see cref="ForegroundWindow"/>).</summary>
    Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default);

    /// <summary>Primary monitor, or all monitors stitched by their positions (§5.2 Screen button).</summary>
    Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default);

    /// <summary>
    /// Region capture (overlay rectangle comes from the Avalonia shell; backend crops).
    /// <paramref name="maxLongEdge"/> default 1024 serves the VLM paths; the
    /// user-facing endpoints pass <c>CaptureOptions.NativeLongEdge</c> so the pixels
    /// a user downloads match the screen resolution (2026-12-26 decision, §16).
    /// </summary>
    Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024);

    /// <summary>Stage-0 info without snapshot: title, process, class, idle state.</summary>
    ForegroundInfo GetForegroundInfo(CancellationToken ct = default);
}
