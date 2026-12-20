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
/// Windows = Windows.Graphics.Capture; Linux = PipeWire ScreenCast portal / XFixes.
/// No real implementation exists on Linux for Phases 0–6 — mock/stub only.
/// </summary>
public interface IScreenCaptureProvider
{
    /// <summary>Snapshot, downscaled to maxLongEdge (default 1024). Image lives in RAM only.</summary>
    Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default);

    /// <summary>Region capture (overlay rectangle comes from the Avalonia shell; backend crops).</summary>
    Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default);

    /// <summary>Stage-0 info without snapshot: title, process, class, idle state.</summary>
    ForegroundInfo GetForegroundInfo(CancellationToken ct = default);
}
