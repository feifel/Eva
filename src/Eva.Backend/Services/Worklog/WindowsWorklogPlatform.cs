using System.Runtime.Versioning;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture.Windows;

namespace Eva.Backend.Services.Worklog;

/// <summary>Stage 0 on Windows: foreground window title + process name (user32, §6.2).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsForegroundWindowProvider : IForegroundWindowProvider
{
    public bool TryGetForeground(out string? windowTitle, out string? processName) =>
        Win32Desktop.TryGetForeground(out _, out windowTitle, out processName);

    public ForegroundWindow? Read() =>
        Win32Desktop.TryGetForeground(out var handle, out var title, out var process)
            ? new ForegroundWindow(handle, title, process, Win32Desktop.IsEvaWindow(handle))
            : null;
}

/// <summary>
/// Idle = no input for <see cref="IdleAfter"/> (GetLastInputInfo) or a locked/inactive
/// session. An unavailable probe means NOT idle — the toggle stays authoritative (§5.4).
/// </summary>
public sealed class WindowsIdleDetector : IIdleDetector
{
    private readonly Func<TimeSpan?> _idleTime;
    private readonly Func<bool> _locked;

    public WindowsIdleDetector(TimeSpan idleAfter, Func<TimeSpan?> idleTime, Func<bool> locked)
    {
        IdleAfter = idleAfter;
        _idleTime = idleTime;
        _locked = locked;
    }

    [SupportedOSPlatform("windows")]
    public static WindowsIdleDetector Create(int idleAfterSeconds) =>
        new(TimeSpan.FromSeconds(idleAfterSeconds), Win32Desktop.IdleTime, Win32Desktop.IsSessionLocked);

    public TimeSpan IdleAfter { get; }

    public bool IsIdle => _locked() || (_idleTime() is { } idle && idle >= IdleAfter);

    /// <summary>
    /// The RAW idle reading (Wave 3a §6.1 inactivity sampler): a session LOCK reports
    /// "unknown" (null) — lock time is not user-input idle on every platform build and
    /// the sampler must not invent a start; IsIdle still treats a lock as idle.
    /// </summary>
    public long? TryGetIdleMilliseconds() =>
        _locked() ? null : _idleTime() is { } idle ? (long)idle.TotalMilliseconds : null;
}

/// <summary>
/// Windows stage-1 probe: a RAM-only WGC snapshot of the FOREGROUND WINDOW (less than the
/// whole screen, and matching the stage-0 context). Unavailable — with the reason — while
/// vision is off or auto capture is disabled.
/// </summary>
public sealed class WindowsWorklogCaptureProbe : IWorklogCaptureProbe
{
    public const string VisionOffReason =
        "Vision is off (vision:useLocalVisionOnly=false) — no screenshots are taken; entries come from window-title rules only";

    public const string Stage1OffReason =
        "Automatic screen capture is off (worklog:stage1Capture=false) — entries come from window-title rules only";

    public const string UnsupportedReason = "Screen capture needs Windows 10 2004 or later";

    private readonly IScreenCaptureProvider _screen;
    private readonly int _maxLongEdge;
    private readonly ILogger _log;

    public WindowsWorklogCaptureProbe(IScreenCaptureProvider screen, string? reason, int maxLongEdge, ILogger log)
    {
        _screen = screen;
        Reason = reason;
        _maxLongEdge = maxLongEdge;
        _log = log;
    }

    public bool CaptureAvailable => Reason is null;

    public string? Reason { get; }

    public string SessionType => WorklogSessionType.Windows;

    /// <summary>Never captures "whatever is in front": a window from stage 0 is required.</summary>
    public Task<ImageInput?> TryCaptureSnapshotAsync(CancellationToken ct = default) =>
        Task.FromResult<ImageInput?>(null);

    public async Task<ImageInput?> TryCaptureSnapshotAsync(ForegroundWindow? window, CancellationToken ct = default)
    {
        if (!CaptureAvailable || window is null || window.Handle == 0)
            return null;
        try
        {
            var shot = await _screen.CaptureWindowAsync(window.Handle, _maxLongEdge, ct);
            return new ImageInput(shot.PngBytes, "image/png");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning("worklog snapshot failed: {Reason}", ex.Message);
            return null;
        }
    }
}
